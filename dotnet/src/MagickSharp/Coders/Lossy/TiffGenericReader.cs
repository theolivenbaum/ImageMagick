using System.Buffers;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Lossy;

/// <summary>
/// The equivalent of TIFFReadRGBAImage(): everything becomes 8-bit RGBA, damaged chunks keep what was decoded, and
/// mirrored orientations are undone.
/// </summary>
internal sealed class TiffGenericReader(ReadOnlyMemory<byte> file, TiffLayout t, Image image, TiffPhotometric photometric)
{
    private readonly byte[] _map = new byte[256];
    private byte[]? _palette;
    private int[]? _crR, _cbB, _crG, _cbG, _lumaTable;
    private int _alpha;

    internal void Run()
    {
        if (!Prepare()) throw new MagickException("sorry, can not handle this kind of TIFF image");
        using TiffCodec codec = new(t, file) { JpegToRgb = photometric == TiffPhotometric.YCbCr && !t.Separate };
        int across = t.ChunksAcross, perPlane = t.ChunksPerPlane, planes = t.Planes;
        int orientation = t.Directory.Int(TiffTag.Orientation, 1);
        bool flipY = orientation is 3 or 4 or 7 or 8, flipX = orientation is 2 or 3 or 6 or 7;
        bool direct = photometric is TiffPhotometric.MinIsBlack or TiffPhotometric.MinIsWhite && image.Channels == 1 && planes == 1 && !t.Subsampled;
        long cost = (long)Math.Min(t.ChunkHeight, t.Height) * Math.Min(t.ChunkWidth, t.Width) * t.Samples * 8;
        RowParallel.ForRange(perPlane, cost, (from, to) =>
        {
            int size = CoderSupport.Size(t.ChunkBytes(t.ChunkHeight));
            byte[] buffer = ArrayPool<byte>.Shared.Rent(checked(size * planes)), rgba = ArrayPool<byte>.Shared.Rent(t.ChunkWidth * 4 + 16);
            byte[]? joined = planes > 1 ? ArrayPool<byte>.Shared.Rent(t.ChunkWidth * planes) : null;
            try
            {
                for (int i = from; i < to; i++)
                {
                    int row = i / across, x = i % across * t.ChunkWidth, y = row * t.ChunkHeight, stored = t.StoredRows(row);
                    int rows = Math.Min(t.Height - y, t.ChunkHeight), columns = Math.Min(t.Width - x, t.ChunkWidth), length = (int)t.ChunkBytes(stored);
                    buffer.AsSpan(0, size * planes).Clear();
                    for (int p = 0; p < planes; p++) codec.Decode(p * perPlane + i, stored, buffer.AsSpan(p * size, length));
                    int rowBytes = (int)t.RowBytes;
                    for (int r = 0; r < rows; r++)
                    {
                        Span<byte> line = rgba.AsSpan(0, columns * 4);
                        if (direct)
                        {
                            Span<float> samples = image.MutableRow(flipY ? t.Height - 1 - (y + r) : y + r).Slice(flipX ? t.Width - x - columns : x, columns);
                            Gray(buffer.AsSpan(r * rowBytes, rowBytes), samples);
                            if (flipX) samples.Reverse();
                            continue;
                        }
                        if (t.Subsampled) Subsampled(buffer, r, line, columns);
                        else if (joined is null) Convert(buffer.AsSpan(r * rowBytes, rowBytes), line, columns);
                        else
                        {
                            for (int p = 0; p < planes; p++)
                            {
                                ReadOnlySpan<byte> s = buffer.AsSpan(p * size + r * rowBytes, columns);
                                for (int k = 0, o = p; k < s.Length; k++, o += planes) joined[o] = s[k];
                            }
                            Convert(joined.AsSpan(0, columns * planes), line, columns);
                        }
                        Store(line, flipY ? t.Height - 1 - (y + r) : y + r, x, columns, flipX);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
                ArrayPool<byte>.Shared.Return(rgba);
                if (joined is not null) ArrayPool<byte>.Shared.Return(joined);
            }
        });
    }

    /// <summary>A gray row without the detour over RGBA.</summary>
    private void Gray(ReadOnlySpan<byte> s, Span<float> d)
    {
        int n = t.Samples, bits = t.Bits;
        if (bits == 1)
        {
            Vector256<int> select = Vector256.Create(128, 64, 32, 16, 8, 4, 2, 1);
            Vector256<float> clear = Vector256.Create(Quantum.FromByte(_map[0])), set = Vector256.Create(Quantum.FromByte(_map[1]));
            for (; d.Length >= 8; d = d[8..], s = s[1..])
                Vector256.ConditionalSelect(Vector256.Equals(Vector256.Create((int)s[0]) & select, Vector256<int>.Zero).AsSingle(), clear, set).CopyTo(d);
        }
        int perByte = 8 / bits, mask = (1 << bits) - 1;
        for (int x = 0; x < d.Length; x++) d[x] = Quantum.FromByte(_map[bits == 8 ? s[x * n] : s[x / perByte] >> (8 - bits - x % perByte * bits) & mask]);
    }

    private void Store(ReadOnlySpan<byte> rgba, int y, int x, int columns, bool flip)
    {
        int n = image.Channels;
        Span<float> row = image.MutableRow(y);
        int d = (flip ? t.Width - 1 - x : x) * n, step = flip ? -n : n;
        for (int i = 0; i < columns; i++, d += step)
        {
            ReadOnlySpan<byte> p = rgba.Slice(4 * i, 4);
            Span<float> q = row.Slice(d, n);
            if (image.ColorChannels == 1) q[0] = Quantum.FromByte(p[2]);
            else
            {
                (q[0], q[1], q[2]) = (Quantum.FromByte(p[0]), Quantum.FromByte(p[1]), Quantum.FromByte(p[2]));
                if (image.ColorChannels == 4) q[3] = 0f;
            }
            if (image.HasAlpha) q[n - 1] = Quantum.FromByte(p[3]);
        }
    }

    private bool Prepare()
    {
        if (t.Bits is not (1 or 2 or 4 or 8)) return false;
        if (t.Extra.Length > 0) _alpha = t.Extra[0] is 1 or 2 ? t.Extra[0] : t.Samples > 3 ? 1 : 0;
        else if (t.Samples == 4 && photometric == TiffPhotometric.Rgb) _alpha = 1;
        if (t.Bits < 8 && t.Samples != 1) return false;
        int range = (1 << t.Bits) - 1;
        switch (photometric)
        {
            case TiffPhotometric.MinIsBlack or TiffPhotometric.MinIsWhite:
                for (int i = 0; i <= range; i++) _map[i] = (byte)((photometric == TiffPhotometric.MinIsWhite ? range - i : i) * 255 / range);
                return true;
            case TiffPhotometric.Palette:
            {
                int n = range + 1;
                if (t.Directory.Count(TiffTag.ColorMap) < 3 * n) return false;
                int shift = 0;
                for (int i = 0; i < 3 * n; i++) if (t.Directory.Int(TiffTag.ColorMap, 0, i) >= 256) { shift = 8; break; }
                _palette = new byte[3 * 256];
                for (int i = 0; i < n; i++)
                    for (int c = 0; c < 3; c++) _palette[3 * i + c] = (byte)(t.Directory.Int(TiffTag.ColorMap, 0, c * n + i) >> shift);
                return true;
            }
            case TiffPhotometric.Rgb: return t.Bits == 8 && t.Samples - Math.Max(t.Extra.Length, t.Samples == 4 ? 1 : 0) >= 3;
            case TiffPhotometric.Separated: return t.Bits == 8 && t.Samples >= 4 && t.Directory.Int(TiffTag.InkSet, 1) == 1;
            case TiffPhotometric.YCbCr:
                if (t.Bits != 8) return false;
                if (t.Compression == TiffCompression.Jpeg && !t.Separate) return t.Samples >= 3;
                return t.Samples == 3 && (t.Separate ? (t.SubsamplingH, t.SubsamplingV) == (1, 1)
                    : (t.SubsamplingH, t.SubsamplingV) is (4, _) or (2, 1) or (2, 2) or (1, 2) or (1, 1)) && PrepareYcc();
            default: return false;
        }
    }

    // ---- YCbCr with the coefficients of the file ------------------------------------------------------------------

    private bool PrepareYcc()
    {
        TiffDirectory d = t.Directory;
        float red = (float)d.Real(TiffTag.YCbCrCoefficients, 0.299f, 0), green = (float)d.Real(TiffTag.YCbCrCoefficients, 0.587f, 1),
            blue = (float)d.Real(TiffTag.YCbCrCoefficients, 0.114f, 2);
        Span<float> reference = [0, 255, 128, 255, 128, 255];
        for (int i = 0; i < 6; i++)
        {
            reference[i] = (float)d.Real(TiffTag.ReferenceBlackWhite, reference[i], i);
            if (!(reference[i] > int.MinValue + 128f && reference[i] < int.MaxValue)) return false;
        }
        if (float.IsNaN(red) || float.IsNaN(green) || green == 0 || float.IsNaN(blue)) return false;
        float f1 = 2 - 2 * red, f2 = red * f1 / green, f3 = 2 - 2 * blue, f4 = blue * f3 / green;
        int d1 = Fix(f1), d2 = -Fix(f2), d3 = Fix(f3), d4 = -Fix(f4);
        (_crR, _cbB, _crG, _cbG, _lumaTable) = (new int[256], new int[256], new int[256], new int[256], new int[256]);
        for (int i = 0, x = -128; i < 256; i++, x++)
        {
            int cr = Limit(Code(x, reference[4] - 128f, reference[5] - 128f, 127)), cb = Limit(Code(x, reference[2] - 128f, reference[3] - 128f, 127));
            _crR[i] = d1 * cr + 32768 >> 16;
            _cbB[i] = d3 * cb + 32768 >> 16;
            _crG[i] = d2 * cr;
            _cbG[i] = d4 * cb + 32768;
            _lumaTable[i] = Limit(Code(x + 128, reference[0], reference[1], 255));
        }
        return true;

        static int Fix(float f) => (int)((!(f >= 0f) ? 0f : f > 2f ? 2f : f) * 65536 + 0.5);
        static float Code(int c, float black, float white, float range) => (c - (int)black) * range / (white - black != 0 ? white - black : 1);
        static int Limit(float f) => (int)(!(f >= -4096f) ? -4096f : f > 4096f ? 4096f : f);
    }

    private void ToRgb(int y, int cb, int cr, Span<byte> target)
    {
        int l = _lumaTable![y];
        target[0] = (byte)Math.Clamp(l + _crR![cr], 0, 255);
        target[1] = (byte)Math.Clamp(l + (_cbG![cb] + _crG![cr] >> 16), 0, 255);
        target[2] = (byte)Math.Clamp(l + _cbB![cb], 0, 255);
        target[3] = 255;
    }

    /// <summary>One row out of data units of h x v luma samples followed by Cb and Cr.</summary>
    private void Subsampled(byte[] data, int row, Span<byte> target, int columns)
    {
        int h = t.SubsamplingH, v = t.SubsamplingV, unit = h * v + 2, line = (t.ChunkWidth + h - 1) / h * unit;
        ReadOnlySpan<byte> units = data.AsSpan(row / v * line, line);
        int inner = row % v * h;
        for (int x = 0; x < columns; x++)
        {
            ReadOnlySpan<byte> u = units.Slice(x / h * unit, unit);
            ToRgb(u[inner + x % h], u[unit - 2], u[unit - 1], target[(4 * x)..]);
        }
    }

    // ---- One contiguous row to RGBA -------------------------------------------------------------------------------

    private void Convert(ReadOnlySpan<byte> s, Span<byte> d, int columns)
    {
        int n = t.Samples;
        switch (photometric)
        {
            case TiffPhotometric.MinIsBlack or TiffPhotometric.MinIsWhite or TiffPhotometric.Palette:
            {
                int bits = t.Bits, mask = (1 << bits) - 1, perByte = 8 / bits;
                bool alpha = n == 2 && _alpha != 0 && _palette is null;
                for (int x = 0; x < columns; x++, d = d[4..])
                {
                    int v = bits == 8 ? s[x * n] : s[x / perByte] >> (8 - bits - x % perByte * bits) & mask;
                    if (_palette is not null) (d[0], d[1], d[2]) = (_palette[3 * v], _palette[3 * v + 1], _palette[3 * v + 2]);
                    else d[0] = d[1] = d[2] = _map[v];
                    d[3] = alpha ? s[2 * x + 1] : (byte)255;
                }
                return;
            }
            case TiffPhotometric.Separated:
                for (int x = 0; x < columns; x++, s = s[n..], d = d[4..])
                {
                    int k = 255 - s[3];
                    for (int c = 0; c < 3; c++) d[c] = (byte)(k * (255 - s[c]) / 255);
                    d[3] = 255;
                }
                return;
            case TiffPhotometric.YCbCr when t.Compression != TiffCompression.Jpeg || t.Separate:
                for (int x = 0; x < columns; x++, s = s[n..], d = d[4..]) ToRgb(s[0], s[1], s[2], d);
                return;
            default:
                for (int x = 0; x < columns; x++, s = s[n..], d = d[4..])
                {
                    s[..3].CopyTo(d);
                    d[3] = n >= 4 && _alpha != 0 ? s[3] : (byte)255;
                    if (n >= 4 && _alpha == 2) for (int c = 0; c < 3; c++) d[c] = (byte)((s[c] * s[3] + 127) / 255);
                }
                return;
        }
    }
}
