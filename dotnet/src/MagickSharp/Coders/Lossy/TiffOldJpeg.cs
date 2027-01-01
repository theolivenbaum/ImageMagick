// Port of libtiff's tif_ojpeg.c (version 4.5.1). Copyright 2005-2009 Joris Van Damme and AWare Systems. See licenses/libtiff.txt.
using System.Buffers;
using System.Buffers.Binary;

namespace MagickSharp.Coders.Lossy;

/// <summary>
/// The JPEG compression of TIFF 6.0 (tif_ojpeg.c). An interchange stream and the strips or tiles, or tables in tags of their
/// own and strips of bare scan data, are put together to one JPEG file per plane, whose samples are left as they are stored.
/// </summary>
internal sealed class TiffOldJpeg : IDisposable
{
    private readonly TiffLayout _layout;
    private readonly ReadOnlyMemory<byte> _file;
    private readonly JpegDecoder?[] _planes;
    private readonly byte[]?[] _quant = new byte[]?[4], _dc = new byte[]?[4], _ac = new byte[]?[4];
    private readonly byte[] _ids = new byte[3], _sampling = new byte[3], _quantIndex = new byte[3], _scanIds = new byte[3], _scanTables = new byte[3];
    /// <summary>The interchange stream, which may be empty, and then the strips or tiles.</summary>
    private readonly List<(int Offset, int Length)> _parts = [];
    private int _part, _position;
    private int _restartInterval, _frameWidth, _frameHeight;
    private int _frame;

    internal TiffOldJpeg(TiffLayout layout, ReadOnlyMemory<byte> file)
    {
        (_layout, _file) = (layout, file);
        layout.Directory.Warn("Deprecated and troublesome old-style JPEG compression mode, please convert to new-style JPEG compression and notify vendor of writing software",
            "OJPEGSetupDecode");
        if (layout.Bits != 8 || layout.Samples is not (1 or 3)) throw new MagickException("old-style JPEG compression needs 1 or 3 samples of 8 bits");
        int h = layout.SubsamplingH, v = layout.SubsamplingV;
        if (layout.ChunkHeight < layout.Height)
        {
            if (layout.ChunkHeight % (v * 8) != 0) throw new MagickException("incompatible vertical subsampling and image strip/tile length");
            _restartInterval = (int)(((long)layout.ChunkWidth + h * 8 - 1) / (h * 8) * (layout.ChunkHeight / (v * 8))) & 0xFFFF;
        }
        ReadOnlySpan<byte> interchange = Interchange(layout.Directory, file.Span, out int start);
        _parts.Add((start, interchange.Length));
        for (int i = 0; i < layout.ChunksPerPlane * layout.Planes; i++) _parts.Add(Part(i));

        _planes = new JpegDecoder?[layout.Planes];
        try
        {
            ReadHeader();
            for (int p = 0; p < _planes.Length; p++)
            {
                if (p > 0) FindScan(p);
                if ((double)_frameWidth * _frameHeight * layout.SamplesPerPlane > MaxSamples(file.Length)) throw CoderSupport.Truncated();
                JpegDecoder d = new(Assemble(p)) { StrictRestarts = true };
                _planes[p] = d;
                d.ReadHeader();
                if (d.Width != layout.ChunkWidth) throw new MagickException($"jpeg_start_decompress() returned image_width = {d.Width}, expected {layout.ChunkWidth}");
                int maxH = 0, maxV = 0;
                foreach (JpegComponent c in d.Components) (maxH, maxV) = (Math.Max(maxH, c.H), Math.Max(maxV, c.V));
                if ((maxH, maxV) != (h, v)) throw new MagickException("JPEG compressed data indicates unexpected subsampling values");
                try { d.Decode(static (_, _, _) => { }); }
                finally { foreach (string warning in d.Warnings) layout.Directory.Warn(warning, "LibJpeg"); }
            }
        }
        // Data that ends in a header or a table that is not there is no error for libtiff, but there is nothing in the strips then.
        catch (EndOfStreamException) { }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// The most samples that a file can sensibly hold, with some to spare for small damaged ones. A block takes two bits at
    /// least, and with 4x4 subsampling 18 blocks make 3072 samples: 683 to the byte.
    /// </summary>
    internal static double MaxSamples(int length) => 1024.0 * length + (1 << 23);

    /// <summary>Whether every plane could be read.</summary>
    internal bool Complete => Array.TrueForAll(_planes, static p => p is not null);

    public void Dispose()
    {
        foreach (JpegDecoder? d in _planes) d?.Dispose();
    }

    /// <summary>What the frame header in the data says about subsampling is right, whatever the tag says.</summary>
    internal static (int H, int V)? FindSampling(TiffDirectory d, ReadOnlySpan<byte> file)
    {
        ReadOnlySpan<byte> s = Interchange(d, file, out _);
        if (s.IsEmpty && d.Integer(d.Has(TiffTag.TileOffsets) ? TiffTag.TileOffsets : TiffTag.StripOffsets) is { } offset && offset < (ulong)file.Length) s = file[(int)offset..];
        while (s.Length >= 4 && s[0] == 0xFF)
        {
            int marker = s[1];
            if (marker == 0xD8) { s = s[2..]; continue; }
            int length = BinaryPrimitives.ReadUInt16BigEndian(s[2..]);
            if (marker == 0xDA || length < 2 || length + 2 > s.Length) return null;
            if (marker is 0xC0 or 0xC1 && length >= 17 && s[9] == 3) return (s[11] >> 4, s[11] & 15);
            s = s[(length + 2)..];
        }
        return null;
    }

    private static ReadOnlySpan<byte> Interchange(TiffDirectory d, ReadOnlySpan<byte> file, out int start)
    {
        start = 0;
        if (d.Integer(TiffTag.JpegInterchangeFormat) is not { } offset || offset == 0 || offset >= (ulong)file.Length) return [];
        start = (int)offset;
        ReadOnlySpan<byte> s = file[start..];
        return d.Integer(TiffTag.JpegInterchangeFormatLength) is { } length && length > 0 && length < (ulong)s.Length ? s[..(int)length] : s;
    }

    /// <summary>Where a strip or tile is: up to the end of the file if its length is missing or wrong.</summary>
    private (int, int) Part(int index)
    {
        (long offset, long count) = _layout.Location(index);
        if (offset <= 0 || offset >= _file.Length) return default;
        return ((int)offset, (int)(count == 0 ? _file.Length - offset : Math.Min(count, _file.Length - offset)));
    }

    private int Peek()
    {
        while (_position >= _parts[_part].Length)
        {
            if (_part + 1 >= _parts.Count) throw new EndOfStreamException();
            _part++;
            _position = 0;
        }
        return _file.Span[_parts[_part].Offset + _position];
    }

    private byte Next()
    {
        int b = Peek();
        _position++;
        return (byte)b;
    }

    private int Word() => Next() << 8 | Next();

    /// <summary>Like libtiff, does not skip more than there is of this part of the data.</summary>
    private void Skip(int n) => _position = Math.Min(_position + n, _parts[_part].Length);

    /// <summary>A length field and what it counts.</summary>
    private byte[] Segment(string marker)
    {
        int n = Word();
        if (n <= 2) throw new MagickException($"corrupt {marker} marker in JPEG data");
        byte[] data = new byte[n - 2];
        foreach (ref byte b in data.AsSpan()) b = Next();
        return data;
    }

    private void ReadHeader()
    {
        int marker = 0;
        while (marker != 0xDA && Peek() == 0xFF)
        {
            Next();
            while ((marker = Next()) == 0xFF) { }
            switch (marker)
            {
                case 0xD8: break;
                case 0xFE or (>= 0xE0 and <= 0xEF):
                    int n = Word();
                    if (n < 2) throw new MagickException("corrupt JPEG data");
                    Skip(n - 2);
                    break;
                case 0xDD:
                    if (Word() != 4) throw new MagickException("corrupt DRI marker in JPEG data");
                    _restartInterval = Word();
                    break;
                case 0xDB:
                    ReadOnlySpan<byte> q = Segment("DQT");
                    for (; q.Length > 0; q = q[65..])
                    {
                        if (q.Length < 65 || (q[0] & 15) > 3) throw new MagickException("corrupt DQT marker in JPEG data");
                        _quant[q[0] & 15] = q[..65].ToArray();
                    }
                    break;
                case 0xC4:
                    byte[] table = Segment("DHT");
                    if (table[0] >> 4 > 1 || (table[0] & 15) > 3) throw new MagickException("corrupt DHT marker in JPEG data");
                    (table[0] < 16 ? _dc : _ac)[table[0] & 15] = table;
                    break;
                case 0xC0 or 0xC1 or 0xC3:
                    ReadFrame(marker);
                    break;
                case 0xDA:
                    ReadScan(0);
                    break;
                default: throw new MagickException($"unknown marker type {marker} in JPEG data");
            }
        }
        if (_frame == 0) UseTables();
    }

    private void ReadFrame(int marker)
    {
        if (_frame != 0) throw new MagickException("corrupt JPEG data");
        byte[] s = Segment("SOF");
        int n = _layout.Samples;
        if (s.Length < 9 || (s.Length - 6) % 3 != 0 || s[5] != (s.Length - 6) / 3) throw new MagickException("corrupt SOF marker in JPEG data");
        if (s[5] != n) throw new MagickException("JPEG compressed data indicates unexpected number of samples");
        if (s[0] != 8) throw new MagickException("JPEG compressed data indicates unexpected number of bits per sample");
        (_frame, _frameHeight, _frameWidth) = (marker, s[1] << 8 | s[2], s[3] << 8 | s[4]);
        if (_frameHeight < _layout.Height) throw new MagickException("JPEG compressed data indicates unexpected height");
        if (_frameWidth < Math.Min(_layout.Width, _layout.ChunkWidth)) throw new MagickException("JPEG compressed data indicates unexpected width");
        if (_frameWidth > _layout.ChunkWidth) throw new MagickException("JPEG compressed data image width exceeds expected image width");
        for (int i = 0; i < n; i++)
        {
            (_ids[i], _sampling[i], _quantIndex[i]) = (s[6 + 3 * i], s[7 + 3 * i], s[8 + 3 * i]);
            if (_sampling[i] != (i == 0 ? _layout.SubsamplingH << 4 | _layout.SubsamplingV : 0x11)) throw new MagickException("JPEG compressed data indicates unexpected subsampling values");
        }
    }

    /// <summary>The scan header of a plane, or of all components.</summary>
    private void ReadScan(int plane)
    {
        int n = _layout.SamplesPerPlane;
        if (_frame == 0 || Word() != 6 + 2 * n || Next() != n) throw new MagickException("corrupt SOS marker in JPEG data");
        for (int i = plane; i < plane + n; i++) (_scanIds[i], _scanTables[i]) = (Next(), Next());
        Skip(3);
    }

    /// <summary>Goes on to the next scan, from the end of the scan header before it.</summary>
    private void FindScan(int plane)
    {
        while (true)
        {
            int b = Next();
            if (b != 0xFF) continue;
            while ((b = Next()) == 0xFF) { }
            if (b == 0xDA) break;
        }
        ReadScan(plane);
    }

    /// <summary>A frame header from the tags, and the tables they point at.</summary>
    private void UseTables()
    {
        TiffLayout t = _layout;
        _frame = 0xC0;
        (_frameWidth, _frameHeight) = (t.ChunkWidth, t.Tiled ? CoderSupport.Size((long)t.ChunksDown * t.ChunkHeight) : t.Height);
        for (int i = 0; i < t.Samples; i++)
        {
            _ids[i] = _scanIds[i] = (byte)i;
            _sampling[i] = (byte)(i == 0 ? t.SubsamplingH << 4 | t.SubsamplingV : 0x11);
            int own = Load(TiffTag.JpegQTables, i, _quant), dc = Load(TiffTag.JpegDcTables, i, _dc), ac = Load(TiffTag.JpegAcTables, i, _ac);
            _quantIndex[i] = own >= 0 ? (byte)own : _quantIndex[i - 1];
            _scanTables[i] = (byte)((dc >= 0 ? dc << 4 : _scanTables[i - 1] & 0xF0) | (ac >= 0 ? ac : _scanTables[i - 1] & 15));
        }
    }

    /// <summary>Reads the table of a component; -1 if it shares that of the component before it.</summary>
    private int Load(TiffTag tag, int i, byte[]?[] tables)
    {
        ulong at = _layout.Directory.Integer(tag, i) ?? 0;
        if (i == 0 && at == 0)
            throw new MagickException($"Missing JPEG tables. `OJPEGReadHeaderInfoSecTables{(tag == TiffTag.JpegQTables ? "Q" : tag == TiffTag.JpegDcTables ? "Dc" : "Ac")}Table'");
        if (at == 0 || i > 0 && at == (_layout.Directory.Integer(tag, i - 1) ?? 0)) return -1;
        if (i == 2 && at == (_layout.Directory.Integer(tag, 0) ?? 0)) throw new MagickException($"corrupt {tag} tag value");
        int count = 64;
        if (tag != TiffTag.JpegQTables)
        {
            count = 16;
            foreach (byte n in Slice(at, 16)) count += n;
        }
        tables[i] = [(byte)(i | (tag == TiffTag.JpegAcTables ? 16 : 0)), .. Slice(at, count)];
        return i;
    }

    private ReadOnlySpan<byte> Slice(ulong at, int length)
        => at <= (ulong)_file.Length && length <= _file.Length - (int)at ? _file.Span.Slice((int)at, length) : throw new EndOfStreamException();

    /// <summary>A JPEG file of one plane: tables, headers and all data from here on, with markers between the strips.</summary>
    private byte[] Assemble(int plane)
    {
        int n = _layout.SamplesPerPlane;
        if (_frameWidth > 65535 || _frameHeight > 65535) throw new MagickException("width or height exceeds limit");
        using PooledBufferWriter w = new();
        w.WriteU16BE(0xFFD8);
        foreach (byte[]? q in _quant) Table(0xDB, q);
        foreach (byte[]? t in _dc) Table(0xC4, t);
        foreach (byte[]? t in _ac) Table(0xC4, t);
        if (_restartInterval != 0)
        {
            w.WriteU16BE(0xFFDD);
            w.WriteU16BE(4);
            w.WriteU16BE(_restartInterval);
        }
        w.WriteU16BE(0xFF00 | _frame);
        w.WriteU16BE(8 + 3 * n);
        w.WriteByte(8);
        w.WriteU16BE(_frameHeight);
        w.WriteU16BE(_frameWidth);
        w.WriteByte(n);
        for (int i = plane; i < plane + n; i++)
        {
            w.WriteByte(_ids[i]);
            w.WriteByte(_sampling[i]);
            w.WriteByte(_quantIndex[i]);
        }
        w.WriteU16BE(0xFFDA);
        w.WriteU16BE(6 + 2 * n);
        w.WriteByte(n);
        for (int i = plane; i < plane + n; i++)
        {
            w.WriteByte(_scanIds[i]);
            w.WriteByte(_scanTables[i]);
        }
        w.WriteByte(0);
        w.WriteByte(63);
        w.WriteByte(0);

        long total = 0;
        int restarts = 0;
        for (int p = _part; p < _parts.Count; p++)
        {
            int skip = p == _part ? _position : 0, length = _parts[p].Length - skip;
            if (length <= 0) continue;
            // Strips may share their data in damaged files.
            if ((total += length + 2) > 2L * _file.Length + 65536) throw new MagickException("strips overlap");
            w.Write(_file.Span.Slice(_parts[p].Offset + skip, length));
            if (p == 0) continue;
            w.WriteByte(0xFF);
            w.WriteByte(p < _parts.Count - 1 ? 0xD0 + (restarts++ & 7) : 0xD9);
        }
        return w.WrittenSpan.ToArray();

        void Table(int marker, byte[]? data)
        {
            if (data is null) return;
            w.WriteU16BE(0xFF00 | marker);
            w.WriteU16BE(data.Length + 2);
            w.Write(data);
        }
    }

    /// <summary>The samples of a strip or tile: data units of luma samples followed by Cb and Cr, or rows of one plane.</summary>
    /// <remarks>Only the first column of tiles has a place in the JPEG image. libtiff goes on with what its buffers hold.</remarks>
    /// <param name="beyond">Whether it read behind the end of the JPEG image.</param>
    /// <returns>False when there is no such image.</returns>
    internal bool Read(int index, int rows, Span<byte> target, out bool beyond)
    {
        beyond = false;
        TiffLayout t = _layout;
        (int plane, index) = Math.DivRem(index, t.ChunksPerPlane);
        if (_planes[plane] is not { } decoder) return false;
        JpegComponent luma = decoder.Components[0];
        if (t.SamplesPerPlane == 1)
        {
            for (int y = 0; y < rows; y++)
            {
                long at = (long)index * t.ChunkHeight + y, back = at - decoder.Height + 1;
                if (back > 0) at -= (back + t.ChunkHeight - 1) / t.ChunkHeight * t.ChunkHeight;
                beyond |= back > 0;
                if (at >= 0) luma.Samples.AsSpan((int)at * luma.Stride, t.ChunkWidth).CopyTo(target[(y * t.ChunkWidth)..]);
            }
            return true;
        }
        JpegComponent cb = decoder.Components[1], cr = decoder.Components[2];
        int h = t.SubsamplingH, v = t.SubsamplingV, unit = h * v + 2, across = (t.ChunkWidth + h - 1) / h, stored = luma.BlockRows / v * 8;
        for (int y = 0; y < (rows + v - 1) / v; y++)
        {
            long at = (long)index * ((t.ChunkHeight + v - 1) / v) + y;
            beyond |= at / 8 * 8 * v >= decoder.Height;
            int row = (int)(at < stored ? at : stored - 8 + at % 8), o = 0;
            ReadOnlySpan<byte> b = cb.Samples.AsSpan(row * cb.Stride, cb.Stride), r = cr.Samples.AsSpan(row * cr.Stride, cr.Stride);
            Span<byte> d = target.Slice(y * across * unit, across * unit);
            for (int x = 0; x < across; x++, o += unit)
            {
                for (int k = 0; k < v; k++) luma.Samples.AsSpan((row * v + k) * luma.Stride + x * h, h).CopyTo(d[(o + k * h)..]);
                (d[o + unit - 2], d[o + unit - 1]) = (b[x], r[x]);
            }
        }
        return true;
    }
}
