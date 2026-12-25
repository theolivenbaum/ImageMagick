// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.JpegXl;

internal enum JxlQuantMode { Library, Identity, Dct2, Dct4, Dct4X8, Afv, Dct, Raw }

/// <summary>QuantEncoding: how a file describes the quantisation steps of the coefficients of one kind of block.</summary>
internal sealed partial class JxlQuantEncoding
{
    private const float AlmostZero = 1e-8f, Sqrt2 = 1.41421356237f;

    private static ReadOnlySpan<byte> SizesX => [1, 1, 1, 1, 2, 4, 1, 1, 2, 1, 1, 8, 4, 16, 8, 32, 16];
    private static ReadOnlySpan<byte> SizesY => [1, 1, 1, 1, 2, 4, 2, 4, 4, 1, 1, 8, 8, 16, 16, 32, 32];

    internal JxlQuantMode Mode;
    /// <summary>Distance bands: a third of them for each channel. Bands4: those of the 4 x 4 part of AFV.</summary>
    internal float[] Bands = [], Bands4 = [];
    /// <summary>The other parameters, by channel.</summary>
    internal float[] Weights = [];
    private float _denominator;
    private int[] _raw = [];

    private static readonly float[]?[] s_library = new float[]?[JxlStrategy.Tables];

    /// <summary>The steps of the predefined table: three channels in a row.</summary>
    internal static float[] LibrarySteps(int table) => s_library[table] ??= Library[table].Steps(table);

    /// <summary>Number of coefficients of one channel.</summary>
    internal static int Size(int table) => 64 * SizesX[table] * SizesY[table];

    internal static JxlQuantEncoding? Read(ref JxlBitReader br, int table, int stream, JxlTree? tree)
    {
        JxlQuantEncoding e = new() { Mode = (JxlQuantMode)br.Read(3) };
        bool small = SizesX[table] * SizesY[table] == 1;
        if (!small && e.Mode is not (JxlQuantMode.Library or JxlQuantMode.Dct or JxlQuantMode.Raw)) throw CoderSupport.Corrupt("quantisation mode");
        switch (e.Mode)
        {
            case JxlQuantMode.Library:
                return null;
            case JxlQuantMode.Identity:
                e.Weights = Numbers(ref br, 9, 64);
                break;
            case JxlQuantMode.Dct2:
                e.Weights = Numbers(ref br, 18, 64);
                break;
            case JxlQuantMode.Dct4:
                e.Weights = Numbers(ref br, 6, 1);
                e.Bands = ReadBands(ref br);
                break;
            case JxlQuantMode.Dct4X8:
                e.Weights = Numbers(ref br, 3, 1);
                e.Bands = ReadBands(ref br);
                break;
            case JxlQuantMode.Afv:
                e.Weights = new float[27];
                for (int i = 0; i < 27; i++) e.Weights[i] = br.F16() * (i % 9 < 6 ? 64 : 1);
                e.Bands = ReadBands(ref br);
                e.Bands4 = ReadBands(ref br);
                break;
            case JxlQuantMode.Dct:
                e.Bands = ReadBands(ref br);
                break;
            default:
                e.ReadRaw(ref br, table, stream, tree);
                break;
        }
        return e;

        static float[] Numbers(ref JxlBitReader br, int count, float factor)
        {
            float[] n = new float[count];
            foreach (ref float v in n.AsSpan())
            {
                v = br.F16();
                if (Math.Abs(v) < AlmostZero) throw CoderSupport.Corrupt("quantisation weights");
                v *= factor;
            }
            return n;
        }

        static float[] ReadBands(ref JxlBitReader br)
        {
            int count = (int)br.Read(4) + 1;
            float[] bands = new float[3 * count];
            for (int i = 0; i < bands.Length; i++)
            {
                bands[i] = br.F16();
                if (i % count != 0) continue;
                if (bands[i] < AlmostZero) throw CoderSupport.Corrupt("quantisation bands");
                bands[i] *= 64;
            }
            return bands;
        }
    }

    private void ReadRaw(ref JxlBitReader br, int table, int stream, JxlTree? tree)
    {
        _denominator = br.F16();
        if (_denominator < AlmostZero) throw CoderSupport.Corrupt("quantisation table");
        int width = SizesX[table] * 8, height = SizesY[table] * 8;
        JxlModularImage image = new(8);
        for (int c = 0; c < 3; c++) image.Channels.Add(new(width, height));
        try
        {
            image.Decode(ref br, stream, tree);
            br.Check();
            image.UndoTransforms(false);
            _raw = new int[3 * width * height];
            for (int c = 0; c < 3; c++) image.Channels[c].Data.AsSpan(0, width * height).CopyTo(_raw.AsSpan(c * width * height));
        }
        finally
        {
            image.Release();
        }
        foreach (int v in _raw)
            if (v <= 0)
                throw CoderSupport.Corrupt("quantisation table");
    }

    private static float Mult(float v) => v > 0 ? 1 + v : 1 / (1 - v);

    private static float[] BandsOf(ReadOnlySpan<float> encoded)
    {
        // One more, for the position right at the end.
        float[] bands = new float[encoded.Length + 1];
        for (int i = 0; i < encoded.Length; i++)
        {
            bands[i] = i == 0 ? encoded[0] : bands[i - 1] * Mult(encoded[i]);
            if (!(bands[i] >= AlmostZero)) throw CoderSupport.Corrupt("quantisation bands");
        }
        return bands;
    }

    /// <summary>GetQuantWeights(): a radial function by its values at equal distances.</summary>
    private static float[] Radial(int rows, int columns, float[] encoded)
    {
        int count = encoded.Length / 3, size = rows * columns;
        float[] output = new float[3 * size];
        Span<float> a = stackalloc float[16], ratio = stackalloc float[16], fraction = stackalloc float[16];
        for (int c = 0; c < 3; c++)
        {
            float[] bands = BandsOf(encoded.AsSpan(c * count, count));
            float scale = (count - 1) / (Sqrt2 + 1e-6f), columnScale = scale / (columns - 1), rowScale = scale / (rows - 1);
            for (int y = 0; y < rows; y++)
            {
                float dy = y * rowScale, dy2 = dy * dy;
                Span<float> row = output.AsSpan(c * size + y * columns, columns);
                if (count == 1)
                {
                    row.Fill(bands[0]);
                    continue;
                }
                for (int x = 0; x < columns; x += 16)
                {
                    int n = Math.Min(16, columns - x);
                    for (int i = 0; i < 16; i++)
                    {
                        float dx = (x + Math.Min(i, n - 1)) * columnScale, at = MathF.Sqrt(MathF.FusedMultiplyAdd(dx, dx, dy2));
                        int index = Math.Min((int)at, count - 1);
                        a[i] = bands[index];
                        ratio[i] = bands[index + 1] / bands[index];
                        fraction[i] = at - index;
                    }
                    (Vector512.Create<float>(a) * JxlColor.Pow(Vector512.Create<float>(ratio), Vector512.Create<float>(fraction))).CopyTo(a);
                    a[..n].CopyTo(row[x..]);
                }
            }
        }
        return output;
    }

    /// <summary>ComputeQuantTable(): the steps, which are one by the weights.</summary>
    internal float[] Steps(int table)
    {
        int rows = 8 * SizesX[table], columns = 8 * SizesY[table], num = rows * columns;
        float[] w = Mode == JxlQuantMode.Dct ? Radial(rows, columns, Bands) : new float[3 * num];
        switch (Mode)
        {
            case JxlQuantMode.Identity:
                for (int c = 0; c < 3; c++)
                {
                    w.AsSpan(64 * c, 64).Fill(Weights[3 * c]);
                    w[64 * c + 1] = w[64 * c + 8] = Weights[3 * c + 1];
                    w[64 * c + 9] = Weights[3 * c + 2];
                }
                break;
            case JxlQuantMode.Dct2:
                for (int i = 0; i < 3 * 64; i++)
                {
                    ReadOnlySpan<float> d = Weights.AsSpan(i / 64 * 6, 6);
                    int x = i & 7, y = i >> 3 & 7, max = Math.Max(x, y);
                    w[i] = max == 0 ? 0xBAD : max < 2 ? d[x == y ? 1 : 0] : max < 4 ? d[Math.Min(x, y) < 2 ? 2 : 3] : d[Math.Min(x, y) < 4 ? 4 : 5];
                }
                break;
            case JxlQuantMode.Dct4:
            {
                float[] r = Radial(4, 4, Bands);
                for (int c = 0; c < 3; c++)
                {
                    for (int i = 0; i < 64; i++) w[c * 64 + i] = r[c * 16 + (i >> 4) * 4 + (i & 7) / 2];
                    w[c * 64 + 1] /= Weights[c * 2];
                    w[c * 64 + 8] /= Weights[c * 2];
                    w[c * 64 + 9] /= Weights[c * 2 + 1];
                }
                break;
            }
            case JxlQuantMode.Dct4X8:
            {
                float[] r = Radial(4, 8, Bands);
                for (int c = 0; c < 3; c++)
                {
                    for (int i = 0; i < 64; i++) w[c * 64 + i] = r[c * 32 + (i >> 4) * 8 + (i & 7)];
                    w[c * 64 + 8] /= Weights[c];
                }
                break;
            }
            case JxlQuantMode.Afv:
                AfvWeights(w);
                break;
            case JxlQuantMode.Raw:
                for (int i = 0; i < w.Length; i++) w[i] = 1f / (_denominator * _raw[i]);
                break;
        }
        foreach (ref float v in w.AsSpan())
        {
            if (!(v < 1f / AlmostZero && v >= AlmostZero)) throw CoderSupport.Corrupt("quantisation table");
            v = 1f / v;
        }
        return w;
    }

    private static ReadOnlySpan<float> AfvFrequencies =>
    [
        0xBAD, 0xBAD, 0.8517778890324296f, 5.37778436506804f, 0xBAD, 0xBAD, 4.734747904497923f, 5.449245381693219f,
        1.6598270267479331f, 4f, 7.275749096817861f, 10.423227632456525f, 2.662932286148962f, 7.630657783650829f, 8.962388608184032f, 12.97166202570235f,
    ];

    private void AfvWeights(float[] w)
    {
        const float Low = 0.8517778890324296f, High = 12.97166202570235f - Low + 1e-6f;
        float[] r8 = Radial(4, 8, Bands), r4 = Radial(4, 4, Bands4);
        for (int c = 0; c < 3; c++)
        {
            ReadOnlySpan<float> e = Weights.AsSpan(9 * c, 9);
            float[] bands = BandsOf(e[5..]);
            Span<float> o = w.AsSpan(c * 64, 64);
            o[0] = 1;
            o[8] = e[0];
            o[1] = e[1];
            o[16] = e[2];
            o[2] = e[3];
            o[18] = e[4];
            for (int y = 0; y < 4; y++)
                for (int x = 0; x < 4; x++)
                {
                    if (x < 2 && y < 2) continue;
                    float at = (AfvFrequencies[y * 4 + x] - Low) * 3 / High;
                    int i = (int)at;
                    o[y * 16 + 2 * x] = bands[i] * JxlColor.Pow(Vector512.Create(bands[i + 1] / bands[i]), Vector512.Create(at - i))[0];
                }
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 8; x++)
                    if (x != 0 || y != 0) o[(2 * y + 1) * 8 + x] = r8[c * 32 + y * 8 + x];
                for (int x = 0; x < 4; x++)
                    if (x != 0 || y != 0) o[y * 16 + 2 * x + 1] = r4[c * 16 + y * 4 + x];
            }
        }
    }
}
