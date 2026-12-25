// Port of the decoders in libtiff's tif_luv.c, tif_pixarlog.c, tif_next.c and tif_thunder.c (version 4.5.1). Copyright 1988-1997
// Sam Leffler, 1991-1997 Silicon Graphics, 1996 Pixar, 1997 Greg Ward Larson. See licenses/libtiff.txt.
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;

namespace MagickSharp.Coders.Lossy;

/// <summary>LogL and LogLuv: logarithmic luminance and CIE (u',v') chromaticities.</summary>
internal static class TiffLogLuv
{
    private const int Rows = 163, Divisions = 16289;
    private const float Step = 0.003500f, FirstV = 0.016940f;
    private const double Ln2 = 0.69314718055994530942, NeutralU = 0.210526316, NeutralV = 0.473684211, Scale = 410.0;

    /// <summary>How decoded rows are stored.</summary>
    internal enum Output { Raw16, Float, Bytes }

    /// <summary>First u' of each row of v'.</summary>
    private static ReadOnlySpan<float> RowStart =>
    [
        .247663f, .243779f, .241684f, .237874f, .235906f, .232153f, .228352f, .226259f, .222371f, .220410f, .214710f, .212714f, .210721f, .204976f, .202986f, .199245f,
        .195525f, .193560f, .189878f, .186216f, .186216f, .182592f, .179003f, .175466f, .172001f, .172001f, .168612f, .168612f, .163575f, .158642f, .158642f, .158642f,
        .153815f, .153815f, .149097f, .149097f, .142746f, .142746f, .142746f, .138270f, .138270f, .138270f, .132166f, .132166f, .126204f, .126204f, .126204f, .120381f,
        .120381f, .120381f, .120381f, .112962f, .112962f, .112962f, .107450f, .107450f, .107450f, .107450f, .100343f, .100343f, .100343f, .095126f, .095126f, .095126f,
        .095126f, .088276f, .088276f, .088276f, .088276f, .081523f, .081523f, .081523f, .081523f, .074861f, .074861f, .074861f, .074861f, .068290f, .068290f, .068290f,
        .068290f, .063573f, .063573f, .063573f, .063573f, .057219f, .057219f, .057219f, .057219f, .050985f, .050985f, .050985f, .050985f, .050985f, .044859f, .044859f,
        .044859f, .044859f, .040571f, .040571f, .040571f, .040571f, .036339f, .036339f, .036339f, .036339f, .032139f, .032139f, .032139f, .032139f, .027947f, .027947f,
        .027947f, .023739f, .023739f, .023739f, .023739f, .019504f, .019504f, .019504f, .016976f, .016976f, .016976f, .016976f, .012639f, .012639f, .012639f, .009991f,
        .009991f, .009991f, .009016f, .009016f, .009016f, .006217f, .006217f, .005097f, .005097f, .005097f, .003909f, .003909f, .002340f, .002389f, .001068f, .001653f,
        .000717f, .001614f, .000270f, .000484f, .001103f, .001242f, .001188f, .001011f, .000709f, .000301f, .002416f, .003251f, .003246f, .004141f, .005963f, .008839f,
        .010490f, .016994f, .023659f,
    ];

    /// <summary>Number of steps of u' in each row.</summary>
    private static ReadOnlySpan<byte> RowSteps =>
    [
        4, 6, 7, 9, 10, 12, 14, 15, 17, 18, 21, 22, 23, 26, 27, 29, 31, 32, 34, 36, 36, 38, 40, 42, 44, 44, 46, 46,
        49, 52, 52, 52, 55, 55, 58, 58, 62, 62, 62, 65, 65, 65, 69, 69, 73, 73, 73, 77, 77, 77, 77, 82, 82, 82, 86, 86,
        86, 86, 91, 91, 91, 95, 95, 95, 95, 100, 100, 100, 100, 105, 105, 105, 105, 110, 110, 110, 110, 115, 115, 115, 115, 119, 119, 119,
        119, 124, 124, 124, 124, 129, 129, 129, 129, 129, 134, 134, 134, 134, 138, 138, 138, 138, 142, 142, 142, 142, 146, 146, 146, 146, 150, 150,
        150, 154, 154, 154, 154, 158, 158, 158, 161, 161, 161, 161, 165, 165, 165, 168, 168, 168, 170, 170, 170, 173, 173, 175, 175, 175, 177, 177,
        177, 170, 164, 157, 150, 143, 136, 129, 123, 115, 109, 103, 97, 89, 82, 76, 69, 62, 55, 47, 40, 31, 21,
    ];

    private static readonly double[] Luminance = BuildLuminance();
    private static readonly byte[] Gray = BuildGray();
    /// <summary>x/y and z/y for every chromaticity index of the 24-bit code, and for those of the 32-bit code.</summary>
    private static readonly Lazy<(double X, double Z)[]> Colors24 = new(() => BuildColors(24)), Colors32 = new(() => BuildColors(32));

    private static double[] BuildLuminance()
    {
        double[] t = new double[32768];
        for (int i = 1; i < t.Length; i++) t[i] = Math.Exp(Ln2 / 256.0 * (i + .5) - Ln2 * 64.0);
        return t;
    }

    private static byte ToByte(double v) => v <= 0.0 ? (byte)0 : v >= 1.0 ? (byte)255 : (byte)(int)(256.0 * Math.Sqrt(v));

    private static byte[] BuildGray()
    {
        byte[] t = new byte[32768];
        for (int i = 0; i < t.Length; i++) t[i] = ToByte(Luminance[i]);
        return t;
    }

    private static (double, double)[] BuildColors(int bits)
    {
        if (bits == 32)
        {
            (double, double)[] all = new (double, double)[65536];
            for (int i = 0; i < all.Length; i++) all[i] = Ratios(1.0 / Scale * ((i >> 8) + .5), 1.0 / Scale * ((i & 255) + .5));
            return all;
        }
        (double, double)[] t = new (double, double)[16384];
        Array.Fill(t, Ratios(NeutralU, NeutralV));
        for (int v = 0, i = 0; v < Rows; v++)
            for (int u = 0; u < RowSteps[v]; u++, i++) t[i] = Ratios(RowStart[v] + (u + .5) * Step, FirstV + (v + .5) * Step);
        return t;

        static (double, double) Ratios(double u, double v)
        {
            double s = 1.0 / (6.0 * u - 16.0 * v + 12.0), x = 9.0 * u * s, y = 4.0 * v * s;
            return (x / y, (1.0 - x - y) / y);
        }
    }

    /// <summary>Decodes rows; false when the data ends early.</summary>
    internal static bool Decode(ReadOnlySpan<byte> s, Span<byte> d, int width, int rowBytes, bool color, bool packed24, Output output)
    {
        uint[] codes = ArrayPool<uint>.Shared.Rent(width);
        try
        {
            for (; d.Length >= rowBytes; d = d[rowBytes..])
            {
                Span<uint> row = codes.AsSpan(0, width);
                if (packed24)
                {
                    if (s.Length < 3L * width) return false;
                    for (int i = 0; i < row.Length; i++) row[i] = (uint)(s[3 * i] << 16 | s[3 * i + 1] << 8 | s[3 * i + 2]);
                    s = s[(3 * width)..];
                }
                else if (!Planes(ref s, row, color ? 4 : 2)) return false;
                if (color) Colors(row, d, packed24); else Grays(row, d, output);
            }
            return true;
        }
        finally { ArrayPool<uint>.Shared.Return(codes); }
    }

    /// <summary>Run-length codes, the most significant bytes of all pixels first.</summary>
    private static bool Planes(ref ReadOnlySpan<byte> s, Span<uint> row, int planes)
    {
        row.Clear();
        for (int shift = 8 * (planes - 1); shift >= 0; shift -= 8)
        {
            Span<uint> d = row;
            while (d.Length > 0 && s.Length > 0)
            {
                int n = s[0];
                if (n >= 128)
                {
                    if (s.Length < 2) break;
                    n = Math.Min(n - 126, d.Length);
                    uint v = (uint)s[1] << shift;
                    for (int i = 0; i < n; i++) d[i] |= v;
                    s = s[2..];
                }
                else
                {
                    s = s[1..];
                    n = Math.Min(Math.Min(n, d.Length), s.Length);
                    for (int i = 0; i < n; i++) d[i] |= (uint)s[i] << shift;
                    s = s[n..];
                }
                d = d[n..];
            }
            if (d.Length > 0) return false;
        }
        return true;
    }

    private static void Grays(ReadOnlySpan<uint> row, Span<byte> d, Output output)
    {
        for (int i = 0; i < row.Length; i++)
        {
            uint v = row[i];
            if (output == Output.Raw16) BinaryPrimitives.WriteUInt16LittleEndian(d[(2 * i)..], (ushort)v);
            else if (output == Output.Bytes) d[i] = v < 32768 ? Gray[v] : (byte)0;
            else BinaryPrimitives.WriteSingleLittleEndian(d[(4 * i)..], (float)(v < 32768 ? Luminance[v] : -Luminance[v & 32767]));
        }
    }

    private static void Colors(ReadOnlySpan<uint> row, Span<byte> d, bool packed24)
    {
        (double X, double Z)[] colors = (packed24 ? Colors24 : Colors32).Value;
        for (int i = 0; i < row.Length; i++, d = d[3..])
        {
            uint v = row[i];
            double y;
            if (packed24)
            {
                int l = (int)(v >> 14) & 0x3FF;
                y = l == 0 ? 0.0 : Math.Exp(Ln2 / 64.0 * (l + .5) - Ln2 * 12.0);
            }
            else y = v >> 16 < 32768 ? Luminance[v >> 16] : 0.0;
            if (y <= 0.0) { d[..3].Clear(); continue; }
            (double cx, double cz) = colors[packed24 ? v & 0x3FFF : v & 0xFFFF];
            float x = (float)(cx * y), z = (float)(cz * y), f = (float)y;
            d[0] = ToByte(2.690 * x + -1.276 * f + -0.414 * z);
            d[1] = ToByte(-1.022 * x + 1.978 * f + 0.044 * z);
            d[2] = ToByte(0.061 * x + -0.224 * f + 1.163 * z);
        }
    }
}

/// <summary>Pixar's companded format: 11-bit logarithmic samples, differenced and deflated.</summary>
internal static class TiffPixarLog
{
    private const int Size = 2048, One = 1250, Mask = 0x7FF;
    private static readonly float[] Linear = Build();
    private static readonly ushort[] Linear16 = Array.ConvertAll(Linear, f => (ushort)Math.Min(f * 65535.0 + 0.5, 65535.0));
    private static readonly byte[] Linear8 = Array.ConvertAll(Linear, f => (byte)Math.Min(f * 255.0 + 0.5, 255.0));

    private static float[] Build()
    {
        float[] t = new float[Size];
        double c = Math.Log(1.004);
        int linear = (int)(1.0 / c);
        c = 1.0 / linear;
        double b = Math.Exp(-c * One), step = b * c * Math.Exp(1.0);
        for (int i = 0; i < Size; i++) t[i] = (float)(i < linear ? i * step : b * Math.Exp(c * i));
        return t;
    }

    internal static bool Decode(ReadOnlySpan<byte> s, Span<byte> d, int width, int stride, int bits, bool big)
    {
        int size = bits == 8 ? 1 : bits == 32 ? 4 : 2, samples = d.Length / size, row = width * stride;
        ushort[] codes = ArrayPool<ushort>.Shared.Rent(samples + stride);
        byte[] raw = ArrayPool<byte>.Shared.Rent(2 * samples);
        try
        {
            using ZLibDecoder z = new();
            if (z.Decompress(s, raw.AsSpan(0, 2 * samples), out _, out int written) == OperationStatus.InvalidData || written != 2 * samples) return false;
            for (int i = 0; i < samples; i++)
                codes[i] = big ? BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(2 * i)) : BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(2 * i));
            // A tile that is not as wide as the image loses what does not fill rows of the image.
            for (int start = 0; start + row <= samples; start += row) Row(codes.AsSpan(start, row + stride), d.Slice(start * size, row * size), stride, bits);
            return true;
        }
        finally { ArrayPool<ushort>.Shared.Return(codes); ArrayPool<byte>.Shared.Return(raw); }
    }

    private static void Row(Span<ushort> w, Span<byte> d, int stride, int bits)
    {
        int n = w.Length - stride;
        bool chain = stride is 3 or 4;
        // For other numbers of samples libtiff leaves the first pixel out of the sums, and adds the last one to the next row.
        if (chain) for (int i = 0; i < stride; i++) if (bits != 11) w[i] &= Mask;
        for (int i = chain ? stride : 2 * stride; i < (chain ? n : n + stride); i++) w[i] += w[i - stride];
        for (int i = 0; i < n; i++)
        {
            int v = w[i] & Mask;
            switch (bits)
            {
                case 8: d[i] = Linear8[v]; break;
                case 16: BinaryPrimitives.WriteUInt16LittleEndian(d[(2 * i)..], Linear16[v]); break;
                case 32: BinaryPrimitives.WriteSingleLittleEndian(d[(4 * i)..], Linear[v]); break;
                case 12: BinaryPrimitives.WriteUInt16LittleEndian(d[(2 * i)..], (ushort)Math.Min(Linear[v] * 2048f, 3071f)); break;
                default: BinaryPrimitives.WriteUInt16LittleEndian(d[(2 * i)..], (ushort)v); break;
            }
        }
    }
}

/// <summary>Run-length codes of the NeXT computer (2 bits per sample) and of ThunderScan (4 bits per sample).</summary>
internal static class TiffRunCodes
{
    internal static bool DecodeNext(ReadOnlySpan<byte> s, Span<byte> d, int width, int rowBytes)
    {
        d.Fill(255);
        // It counts in rows of the image, in tiles too.
        if (d.Length % rowBytes != 0) return false;
        for (; s.Length > 0 && d.Length > 0; d = d[rowBytes..])
        {
            Span<byte> row = d[..rowBytes];
            int n = s[0];
            s = s[1..];
            if (n == 0)
            {
                if (s.Length < rowBytes) return false;
                s[..rowBytes].CopyTo(row);
                s = s[rowBytes..];
                continue;
            }
            if (n == 0x40)
            {
                if (s.Length < 4) return false;
                int offset = s[0] << 8 | s[1], length = s[2] << 8 | s[3];
                if (s.Length < 4 + length || offset + length > rowBytes) return false;
                s.Slice(4, length).CopyTo(row[offset..]);
                s = s[(4 + length)..];
                continue;
            }
            for (int x = 0; ;)
            {
                int gray = n >> 6;
                for (int k = n & 0x3F; k > 0 && x < width && x >> 2 < rowBytes; k--, x++)
                {
                    int shift = 6 - 2 * (x & 3);
                    row[x >> 2] = (byte)((x & 3) == 0 ? gray << 6 : row[x >> 2] | gray << shift);
                }
                if (x >= width) break;
                if (x >> 2 >= rowBytes || s.Length == 0) return false;
                n = s[0];
                s = s[1..];
            }
        }
        return true;
    }

    private static ReadOnlySpan<sbyte> Deltas2 => [0, 1, 0, -1];
    private static ReadOnlySpan<sbyte> Deltas3 => [0, 1, 2, 3, 0, -3, -2, -1];

    internal static bool DecodeThunder(ReadOnlySpan<byte> s, Span<byte> d, int width, int rowBytes)
    {
        for (; d.Length >= rowBytes && rowBytes > 0; d = d[rowBytes..])
        {
            Span<byte> row = d[..rowBytes];
            int x = 0, last = 0;
            while (s.Length > 0 && x < width)
            {
                int n = s[0];
                s = s[1..];
                switch (n >> 6)
                {
                    case 0:
                    {
                        int run = n & 63;
                        // libtiff does not store a run up to the end of the row, except for the second half of a byte. An
                        // overlong run is damage, found below.
                        int stored = x + run < width ? run : run > 0 && (x & 1) != 0 ? 1 : 0;
                        for (int i = x; i < Math.Min(x + stored, width); i++) Set(row, i, last);
                        x += run;
                        break;
                    }
                    case 1:
                        for (int shift = 4; shift >= 0; shift -= 2) if ((n >> shift & 3) is var a && a != 2) Put(row, ref x, ref last, last + Deltas2[a], width);
                        break;
                    case 2:
                        for (int shift = 3; shift >= 0; shift -= 3) if ((n >> shift & 7) is var b && b != 4) Put(row, ref x, ref last, last + Deltas3[b], width);
                        break;
                    default: Put(row, ref x, ref last, n, width); break;
                }
            }
            if (x != width) return false;
        }
        return true;

        static void Put(Span<byte> row, ref int x, ref int last, int v, int width)
        {
            last = v & 15;
            if (x < width) Set(row, x++, last);
        }

        static void Set(Span<byte> row, int x, int v) => row[x >> 1] = (byte)((x & 1) != 0 ? row[x >> 1] & 0xF0 | v : v << 4);
    }
}
