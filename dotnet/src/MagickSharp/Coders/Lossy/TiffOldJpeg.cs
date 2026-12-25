using System.Buffers;
using System.Buffers.Binary;

namespace MagickSharp.Coders.Lossy;

/// <summary>
/// The JPEG compression of TIFF 6.0 (tif_ojpeg.c). An interchange stream and the strips, or tables in tags of their own and
/// strips of bare scan data, are put together to one JPEG file, whose samples are left as they are stored.
/// </summary>
internal sealed class TiffOldJpeg : IDisposable
{
    private readonly TiffLayout _layout;
    private readonly JpegDecoder _decoder;

    internal TiffOldJpeg(TiffLayout layout, ReadOnlyMemory<byte> file)
    {
        _layout = layout;
        if (layout.Bits != 8 || layout.Separate || layout.Samples is not (1 or 3)) throw new MagickException("old-style JPEG compression needs 1 or 3 samples of 8 bits");
        if (layout.Tiled) throw new MagickException("tiles of old-style JPEG data are not supported");
        _decoder = new(Assemble(file));
        try
        {
            _decoder.ReadHeader();
            if (_decoder.Components.Count != layout.Samples) throw new MagickException("JPEG compressed data indicates unexpected number of samples");
            if (_decoder.Width < layout.Width || _decoder.Height < layout.Height) throw new MagickException("JPEG compressed data indicates unexpected size");
            for (int i = 0; i < layout.Samples; i++)
            {
                JpegComponent c = _decoder.Components[i];
                if (layout.Samples == 3 && (c.H, c.V) != (i == 0 ? (layout.SubsamplingH, layout.SubsamplingV) : (1, 1))) throw new MagickException("JPEG compressed data indicates unexpected subsampling values");
            }
            _decoder.Decode(static (_, _, _) => { });
        }
        catch
        {
            _decoder.Dispose();
            throw;
        }
    }

    public void Dispose() => _decoder.Dispose();

    /// <summary>What the frame header in the data says about subsampling is right, whatever the tag says.</summary>
    internal static (int H, int V)? FindSampling(TiffDirectory d, ReadOnlySpan<byte> file)
    {
        ReadOnlySpan<byte> s = Interchange(d, file);
        if (s.IsEmpty && d.Integer(TiffTag.StripOffsets) is { } offset && offset < (ulong)file.Length) s = file[(int)offset..];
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

    private static ReadOnlySpan<byte> Interchange(TiffDirectory d, ReadOnlySpan<byte> file)
    {
        if (d.Integer(TiffTag.JpegInterchangeFormat) is not { } offset || offset == 0 || offset >= (ulong)file.Length) return [];
        ReadOnlySpan<byte> s = file[(int)offset..];
        return d.Integer(TiffTag.JpegInterchangeFormatLength) is { } length && length > 0 && length < (ulong)s.Length ? s[..(int)length] : s;
    }

    private byte[] Assemble(ReadOnlyMemory<byte> file)
    {
        TiffDirectory d = _layout.Directory;
        using PooledBufferWriter w = new();
        ReadOnlySpan<byte> interchange = Interchange(d, file.Span);
        int strips = _layout.ChunksPerPlane;
        if (interchange.Length > 0) w.Write(interchange);
        else if (!_layout.Encoded(file, 0).Span.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8])) WriteHeader(w, file.Span, strips);
        long total = w.WrittenCount;
        for (int i = 0; i < strips; i++)
        {
            ReadOnlySpan<byte> s = _layout.Encoded(file, i).Span;
            // Strips may share their data in damaged files.
            if ((total += s.Length + 2) > 2L * file.Length + 65536) throw new MagickException("strips overlap");
            w.Write(s);
            w.WriteByte(0xFF);
            w.WriteByte(i < strips - 1 ? 0xD0 + (i & 7) : 0xD9);
        }
        return w.WrittenSpan.ToArray();
    }

    private void WriteHeader(PooledBufferWriter w, ReadOnlySpan<byte> file, int strips)
    {
        TiffLayout t = _layout;
        int samples = t.Samples, h = samples == 1 ? 1 : t.SubsamplingH, v = samples == 1 ? 1 : t.SubsamplingV;
        w.WriteU16BE(0xFFD8);
        Span<byte> tables = stackalloc byte[samples];
        for (int i = 0; i < samples; i++)
        {
            // Tables that several components share are written once.
            int same = 0;
            while (Position(TiffTag.JpegQTables, same) != Position(TiffTag.JpegQTables, i)) same++;
            tables[i] = (byte)same;
            if (same < i) continue;
            w.WriteU16BE(0xFFDB);
            w.WriteU16BE(67);
            w.WriteByte(i);
            w.Write(Slice(file, Position(TiffTag.JpegQTables, i), 64));
        }
        for (int i = 0; i < samples; i++)
            foreach (TiffTag tag in (ReadOnlySpan<TiffTag>)[TiffTag.JpegDcTables, TiffTag.JpegAcTables])
            {
                long at = Position(tag, i);
                int count = 0;
                foreach (byte n in Slice(file, at, 16)) count += n;
                w.WriteU16BE(0xFFC4);
                w.WriteU16BE(19 + count);
                w.WriteByte(i | (tag == TiffTag.JpegAcTables ? 16 : 0));
                w.Write(Slice(file, at, 16 + count));
            }
        if (strips > 1)
        {
            int units = (t.ChunkWidth + 8 * h - 1) / (8 * h) * (t.ChunkHeight / (8 * v));
            if (units is < 1 or > 65535) throw new MagickException("improper strips of old-style JPEG data");
            w.WriteU16BE(0xFFDD);
            w.WriteU16BE(4);
            w.WriteU16BE(units);
        }
        if (t.Width > 65535 || t.Height > 65535) throw new MagickException("width or height exceeds limit");
        w.WriteU16BE(0xFFC0);
        w.WriteU16BE(8 + 3 * samples);
        w.WriteByte(8);
        w.WriteU16BE(t.Height);
        w.WriteU16BE(t.Width);
        w.WriteByte(samples);
        for (int i = 0; i < samples; i++)
        {
            w.WriteByte(i);
            w.WriteByte(i == 0 ? h << 4 | v : 0x11);
            w.WriteByte(tables[i]);
        }
        w.WriteU16BE(0xFFDA);
        w.WriteU16BE(6 + 2 * samples);
        w.WriteByte(samples);
        for (int i = 0; i < samples; i++)
        {
            w.WriteByte(i);
            w.WriteByte(i * 17);
        }
        w.WriteByte(0);
        w.WriteByte(63);
        w.WriteByte(0);

        long Position(TiffTag tag, int i) => t.Directory.Integer(tag, i) is { } p and > 0 ? (long)Math.Min(p, int.MaxValue) : throw new MagickException($"missing JPEG tables in \"{tag}\"");

        static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> file, long at, int length)
            => at + length <= file.Length ? file.Slice((int)at, length) : throw CoderSupport.Truncated();
    }

    /// <summary>The samples of a strip: data units of luma samples followed by Cb and Cr, or gray rows.</summary>
    internal void Read(int index, int rows, Span<byte> target)
    {
        TiffLayout t = _layout;
        int top = index * t.ChunkHeight;
        JpegComponent luma = _decoder.Components[0];
        if (t.Samples == 1)
        {
            for (int y = 0; y < rows && top + y < luma.BlocksHigh * 8; y++)
                luma.Samples.AsSpan((top + y) * luma.Stride, t.ChunkWidth).CopyTo(target[(y * t.ChunkWidth)..]);
            return;
        }
        JpegComponent cb = _decoder.Components[1], cr = _decoder.Components[2];
        int h = t.SubsamplingH, v = t.SubsamplingV, unit = h * v + 2, across = (t.ChunkWidth + h - 1) / h;
        for (int y = 0; y < (rows + v - 1) / v; y++)
        {
            int row = top / v + y, o = 0;
            if (row >= cb.BlocksHigh * 8 || (row + 1) * v > luma.BlockRows * 8) return;
            ReadOnlySpan<byte> b = cb.Samples.AsSpan(row * cb.Stride, cb.Stride), r = cr.Samples.AsSpan(row * cr.Stride, cr.Stride);
            Span<byte> d = target.Slice(y * across * unit, across * unit);
            for (int x = 0; x < Math.Min(across, luma.Stride / h); x++, o += unit)
            {
                for (int k = 0; k < v; k++) luma.Samples.AsSpan((row * v + k) * luma.Stride + x * h, h).CopyTo(d[(o + k * h)..]);
                (d[o + unit - 2], d[o + unit - 1]) = (b[x], r[x]);
            }
        }
    }
}
