// Derived from OpenEXR 3.1.5 (ImfRgbaFile.cpp, ImfRgbaYca.cpp, ImfChromaticities.cpp, ImfHeader.cpp, ImfOutputFile.cpp) and
// Imath 3.1.9 (half.h). SPDX-License-Identifier: BSD-3-Clause.
// Copyright Contributors to the OpenEXR Project. See licenses/openexr.txt.
using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics.Tensors;

namespace MagickSharp.Coders.Exr;

/// <summary>Writes what the RGBA interface of the library writes: scan lines with half samples.</summary>
internal static class ExrWriter
{
    [Flags]
    private enum Parts { None, R = 1, G = 2, B = 4, A = 8, Y = 16, Chroma = 32, Rgb = 7, Rgba = 15 }

    private const int Taps = 27, Reach = 13;

    /// <summary>decimateChromaHoriz() and decimateChromaVert(): the weight of the pixel itself and of those at odd distances.</summary>
    private static readonly (int Offset, float Weight)[] s_filter =
    [
        (-13, 0.001064f), (-11, -0.003771f), (-9, 0.009801f), (-7, -0.021586f), (-5, 0.043978f), (-3, -0.093067f), (-1, 0.313659f), (0, 0.499846f),
        (1, 0.313659f), (3, -0.093067f), (5, 0.043978f), (7, -0.021586f), (9, 0.009801f), (11, -0.003771f), (13, 0.001064f),
    ];

    public static void Write(Image image, IBufferWriter<byte> output, MagickSettings settings)
    {
        ExrCompression compression = settings.Compression?.ToUpperInvariant() switch
        {
            "RLE" => ExrCompression.Rle,
            "ZIPS" => ExrCompression.ZipS,
            "ZIP" => ExrCompression.Zip,
            "PIZ" => ExrCompression.Piz,
            "PXR24" => ExrCompression.Pxr24,
            "B44" => ExrCompression.B44,
            "B44A" => ExrCompression.B44A,
            "DWAA" => ExrCompression.Dwaa,
            "DWAB" => ExrCompression.Dwab,
            _ => ExrCompression.None,
        };
        Parts parts = SelectParts(image, settings);
        List<ExrChannel> channels = ChannelsOf(parts);
        foreach (ExrChannel c in channels)
        {
            const string Problem = "in the image's data window is not a multiple of the";
            if (image.Width % c.XSampling != 0) throw new MagickException($"unable to open image 'Number of pixels per row {Problem} x subsampling factor of the \"{c.Name}\" channel.'");
            if (image.Height % c.YSampling != 0) throw new MagickException($"unable to open image 'Number of pixels per column {Problem} y subsampling factor of the \"{c.Name}\" channel.'");
        }

        int lines = ExrFile.LinesOf(compression), chunks = (image.Height + lines - 1) / lines;
        // Threads take groups of chunks of about a megabyte, whatever the number of lines in a chunk.
        int chunkBytes = CoderSupport.Size(2L * image.Width * lines * channels.Count), group = Math.Clamp((1 << 20) / (chunkBytes + 8), 1, chunks);
        PooledBufferWriter?[] packed = new PooledBufferWriter?[(chunks + group - 1) / group];
        int[] sizes = ArrayPool<int>.Shared.Rent(chunks);
        using LumaRows? luma = (parts & (Parts.Y | Parts.Chroma)) != 0 ? new(image, (parts & Parts.Chroma) != 0) : null;
        try
        {
            RowParallel.ForRange(packed.Length, (long)chunkBytes * group * (compression == ExrCompression.None ? 1 : 8), (from, to) =>
            {
                byte[] raw = ArrayPool<byte>.Shared.Rent(chunkBytes);
                float[] scratch = ArrayPool<float>.Shared.Rent(image.Width);
                try
                {
                    using PooledBufferWriter attempt = new(chunkBytes);
                    for (int g = from; g < to; g++)
                    {
                        int first = g * group, last = Math.Min(first + group, chunks);
                        PooledBufferWriter target = packed[g] = new((chunkBytes + 8) * (last - first));
                        for (int i = first; i < last; i++) sizes[i] = WriteChunk(i, raw, scratch, attempt, target);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(raw);
                    ArrayPool<float>.Shared.Return(scratch);
                }
            });
            using PooledBufferWriter header = new(1024);
            WriteHeader(header, channels, compression, image.Width, image.Height);
            long at = header.WrittenCount + 8L * chunks;
            foreach (int size in sizes.AsSpan(0, chunks))
            {
                BinaryPrimitives.WriteInt64LittleEndian(header.GetSpan(8), at);
                header.Advance(8);
                at += size;
            }
            Copy(header.WrittenSpan, output);
            foreach (PooledBufferWriter? g in packed) Copy(g!.WrittenSpan, output);
        }
        finally
        {
            foreach (PooledBufferWriter? g in packed) g?.Dispose();
            ArrayPool<int>.Shared.Return(sizes);
        }

        int WriteChunk(int index, Span<byte> raw, Span<float> scratch, PooledBufferWriter attempt, PooledBufferWriter target)
        {
            int y0 = index * lines, count = Math.Min(lines, image.Height - y0), size = 0;
            for (int y = y0; y < y0 + count; y++)
                foreach (ExrChannel c in channels)
                {
                    if (y % c.YSampling != 0) continue;
                    int n = image.Width / c.XSampling;
                    Span<byte> line = raw.Slice(size, 2 * n);
                    if (luma is not null && c.Name != "A") luma.Get(c.Name, y, line);
                    else ToHalves(image, y, c.Name, scratch[..n], line);
                    size += line.Length;
                }
            ReadOnlySpan<byte> best = raw[..size];
            if (compression != ExrCompression.None)
            {
                attempt.Clear();
                ExrCodecs.Encode(compression, ExrPlane.Of(channels, image.Width, count, y0), y0, count, best, attempt);
                // What did not shrink is stored.
                if (attempt.WrittenCount < size) best = attempt.WrittenSpan;
            }
            target.WriteU32LE((uint)y0);
            target.WriteU32LE((uint)best.Length);
            best.CopyTo(target.GetSpan(best.Length));
            target.Advance(best.Length);
            return best.Length + 8;
        }

        static void Copy(ReadOnlySpan<byte> s, IBufferWriter<byte> output)
        {
            s.CopyTo(output.GetSpan(s.Length));
            output.Advance(s.Length);
        }
    }

    /// <summary>What -define exr:color-type and -sampling-factor ask for.</summary>
    private static Parts SelectParts(Image image, MagickSettings settings)
    {
        Parts parts = Parts.None;
        if (settings.Option("exr:color-type") is { } type)
        {
            parts = type.ToUpperInvariant() switch
            {
                "RGB" => Parts.Rgb,
                "RGBA" => Parts.Rgba,
                "YC" => Parts.Y | Parts.Chroma,
                "YCA" => Parts.Y | Parts.Chroma | Parts.A,
                "Y" => Parts.Y,
                "YA" => Parts.Y | Parts.A,
                "R" => Parts.R,
                "G" => Parts.G,
                "B" => Parts.B,
                "A" => Parts.A,
                _ => Parts.None,
            };
            if (parts == Parts.None) settings.Session.Warn($"ignoring invalid defined exr:color-type ={type}");
        }
        int factor = 0;
        if (settings.SamplingFactor is { } sampling)
        {
            factor = ParseFactor(sampling);
            if (factor is not (1 or 2)) settings.Session.Warn($"ignoring sampling-factor ={sampling}");
            else if (parts != Parts.None && factor != ((parts & Parts.Chroma) != 0 ? 2 : 1)) settings.Session.Warn($"sampling-factor and color type mismatch ={sampling}");
        }
        if (parts != Parts.None) return parts;
        parts = factor == 2 ? Parts.Y | Parts.Chroma : Parts.Rgb;
        return image.HasAlpha ? parts | Parts.A : parts;
    }

    private static int ParseFactor(string s)
    {
        Span<int> f = stackalloc int[3];
        int count = Scan(s, ':', f);
        if (count == 3) return f[0] == f[1] && f[1] == f[2] ? 1 : f[0] == 2 * f[1] && f[2] == 0 ? 2 : f[0];
        return Scan(s, 'x', f) >= 2 && f[0] != f[1] ? 0 : f[0];

        // sscanf() with numbers between separators.
        static int Scan(ReadOnlySpan<char> s, char separator, Span<int> values)
        {
            for (int n = 0; n < values.Length; n++)
            {
                s = s.TrimStart();
                int length = 0;
                if (s.Length > 0 && s[0] is '+' or '-') length++;
                while (length < s.Length && char.IsAsciiDigit(s[length])) length++;
                if (!int.TryParse(s[..length], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int v)) return n;
                values[n] = v;
                if (length >= s.Length || s[length] != separator) return n + 1;
                s = s[(length + 1)..];
            }
            return values.Length;
        }
    }

    private static List<ExrChannel> ChannelsOf(Parts parts)
    {
        List<ExrChannel> channels = [];
        Add(Parts.A, "A");
        Add(Parts.B, "B");
        Add(Parts.Chroma, "BY");
        Add(Parts.G, "G");
        Add(Parts.R, "R");
        Add(Parts.Chroma, "RY");
        Add(Parts.Y, "Y");
        return channels;

        void Add(Parts part, string name)
        {
            int sampling = part == Parts.Chroma ? 2 : 1;
            if ((parts & part) != 0) channels.Add(new(name, ExrPixelType.Half, sampling == 2, sampling, sampling));
        }
    }

    private static void WriteHeader(PooledBufferWriter o, List<ExrChannel> channels, ExrCompression compression, int width, int height)
    {
        o.WriteU32LE(20000630);
        o.WriteU32LE(2);
        Attribute("channels", "chlist", channels.Sum(static c => c.Name.Length + 17) + 1);
        foreach (ExrChannel c in channels)
        {
            o.Write(c.Name);
            o.WriteByte(0);
            o.WriteU32LE((uint)c.Type);
            o.WriteU32LE(c.Linear ? 1u : 0);
            o.WriteU32LE((uint)c.XSampling);
            o.WriteU32LE((uint)c.YSampling);
        }
        o.WriteByte(0);
        Attribute("compression", "compression", 1);
        o.WriteByte((int)compression);
        foreach (string name in (ReadOnlySpan<string>)["dataWindow", "displayWindow"])
        {
            Attribute(name, "box2i", 16);
            o.WriteU32LE(0);
            o.WriteU32LE(0);
            o.WriteU32LE((uint)width - 1);
            o.WriteU32LE((uint)height - 1);
        }
        Attribute("lineOrder", "lineOrder", 1);
        o.WriteByte(0);
        Attribute("pixelAspectRatio", "float", 4);
        o.WriteU32LE(BitConverter.SingleToUInt32Bits(1f));
        Attribute("screenWindowCenter", "v2f", 8);
        o.WriteU32LE(0);
        o.WriteU32LE(0);
        Attribute("screenWindowWidth", "float", 4);
        o.WriteU32LE(BitConverter.SingleToUInt32Bits(1f));
        o.WriteByte(0);

        void Attribute(string name, string type, int size)
        {
            o.Write(name);
            o.WriteByte(0);
            o.Write(type);
            o.WriteByte(0);
            o.WriteU32LE((uint)size);
        }
    }

    // ---- Samples -----------------------------------------------------------------------------------------------------

    private static void ToHalves(Image image, int y, string channel, Span<float> scratch, Span<byte> target)
    {
        if (channel == "A" && !image.HasAlpha) scratch.Fill(Quantum.Range);
        else Planes.Extract(image.Row(y), scratch, channel switch { "A" => image.Channels - 1, "G" when image.ColorChannels > 1 => 1, "B" when image.ColorChannels > 1 => 2, _ => 0 }, image.Channels);
        SampleConversion.ToHalf(scratch, target);
    }

    /// <summary>
    /// RgbaOutputFile::ToYca: luminance and chroma, the latter filtered to half the width and height. The values are rounded to
    /// halves after every step, as the library does. Luminance alone is neither filtered nor rounded.
    /// </summary>
    private sealed class LumaRows : IDisposable
    {
        private const int LumaBits = 7, ChromaBits = 5;

        private readonly int _width, _height;
        private readonly bool _hasChroma;
        private readonly float[] _y, _ry, _by;

        public LumaRows(Image image, bool hasChroma)
        {
            (_width, _height, _hasChroma) = (image.Width, image.Height, hasChroma);
            int half = _width / 2;
            _y = ArrayPool<float>.Shared.Rent(_width * _height);
            _ry = hasChroma ? ArrayPool<float>.Shared.Rent(half * _height) : [];
            _by = hasChroma ? ArrayPool<float>.Shared.Rent(half * _height) : [];
            RowParallel.ForRange(_height, _width * 16L, (from, to) =>
            {
                float[] scratch = ArrayPool<float>.Shared.Rent(5 * _width + 4 * Reach);
                Half[] halves = ArrayPool<Half>.Shared.Rent(_width);
                try
                {
                    Span<float> r = scratch.AsSpan(0, _width), g = scratch.AsSpan(_width, _width), b = scratch.AsSpan(2 * _width, _width);
                    Span<float> ry = scratch.AsSpan(3 * _width, _width + 2 * Reach), by = scratch.AsSpan(4 * _width + 2 * Reach, _width + 2 * Reach);
                    for (int y = from; y < to; y++)
                    {
                        Load(image, y, 0, r, halves);
                        Load(image, y, 1, g, halves);
                        Load(image, y, 2, b, halves);
                        Convert(r, g, b, _y.AsSpan(y * _width, _width), ry.Slice(Reach, _width), by.Slice(Reach, _width));
                        if (!_hasChroma) continue;
                        Decimate(ry, _ry.AsSpan(y * half, half));
                        Decimate(by, _by.AsSpan(y * half, half));
                    }
                }
                finally
                {
                    ArrayPool<float>.Shared.Return(scratch);
                    ArrayPool<Half>.Shared.Return(halves);
                }
            });
        }

        private static void Load(Image image, int y, int channel, Span<float> line, Span<Half> halves)
        {
            Planes.Extract(image.Row(y), line, image.ColorChannels > 1 ? channel : 0, image.Channels);
            for (int i = 0; i < line.Length; i++) line[i] = (float)(Quantum.Scale * line[i]);
            TensorPrimitives.ConvertToHalf(line, halves);
            TensorPrimitives.ConvertToSingle(halves[..line.Length], line);
        }

        /// <summary>RGBAtoYCA().</summary>
        private static void Convert(ReadOnlySpan<float> red, ReadOnlySpan<float> green, ReadOnlySpan<float> blue, Span<float> y, Span<float> ry, Span<float> by)
        {
            const float Largest = 65504;
            (float wr, float wg, float wb) = s_weights;
            for (int i = 0; i < red.Length; i++)
            {
                float r = Clean(red[i]), g = Clean(green[i]), b = Clean(blue[i]);
                if (r == g && g == b)
                {
                    (y[i], ry[i], by[i]) = (g, 0, 0);
                    continue;
                }
                float v = y[i] = Round(r * wr + g * wg + b * wb);
                ry[i] = Math.Abs(r - v) < Largest * v ? Round((r - v) / v) : 0;
                by[i] = Math.Abs(b - v) < Largest * v ? Round((b - v) / v) : 0;
            }

            static float Clean(float v) => float.IsFinite(v) && v >= 0 ? v : 0;
        }

        private static float Round(float v) => (float)(Half)v;

        /// <summary>computeYw() for the primaries of Rec. ITU-R BT.709.</summary>
        private static readonly (float R, float G, float B) s_weights = Weights();

        private static (float R, float G, float B) Weights()
        {
            const float Rx = 0.6400f, Ry = 0.3300f, Gx = 0.3000f, Gy = 0.6000f, Bx = 0.1500f, By = 0.0600f, Wx = 0.3127f, Wy = 0.3290f, Y = 1;
            float x = Wx * Y / Wy, z = (1 - Wx - Wy) * Y / Wy;
            float d = Rx * (By - Gy) + Bx * (Gy - Ry) + Gx * (Ry - By);
            float r = (x * (By - Gy) - Gx * (Y * (By - 1) + By * (x + z)) + Bx * (Y * (Gy - 1) + Gy * (x + z))) / d * Ry;
            float g = (x * (Ry - By) + Rx * (Y * (By - 1) + By * (x + z)) - Bx * (Y * (Ry - 1) + Ry * (x + z))) / d * Gy;
            float b = (x * (Gy - Ry) - Rx * (Y * (Gy - 1) + Gy * (x + z)) + Gx * (Y * (Ry - 1) + Ry * (x + z))) / d * By;
            float sum = r + g + b;
            return (r / sum, g / sum, b / sum);
        }

        /// <summary>Every second pixel of a filtered line that has room for the margins.</summary>
        private void Decimate(Span<float> line, Span<float> target)
        {
            line[..Reach].Fill(line[Reach]);
            // The library repeats the last pixel but one.
            line[(Reach + _width)..].Fill(line[Reach + _width - 2]);
            for (int i = 0; i < target.Length; i++)
            {
                ReadOnlySpan<float> s = line.Slice(2 * i, Taps);
                float sum = 0;
                foreach ((int offset, float weight) in s_filter) sum += s[Reach + offset] * weight;
                target[i] = Round(sum);
            }
        }

        public void Get(string channel, int y, Span<byte> target)
        {
            if (channel == "Y")
            {
                ReadOnlySpan<float> s = _y.AsSpan(y * _width, _width);
                for (int x = 0; x < s.Length; x++) BinaryPrimitives.WriteHalfLittleEndian(target[(2 * x)..], _hasChroma ? Truncate((Half)s[x], LumaBits) : (Half)s[x]);
                return;
            }
            float[] plane = channel == "RY" ? _ry : _by;
            int n = target.Length / 2;
            float[] scratch = ArrayPool<float>.Shared.Rent(n);
            try
            {
                Span<float> sum = scratch.AsSpan(0, n);
                // Images of fewer lines than the filter reaches are not filtered vertically.
                if (_height < Reach) plane.AsSpan(y * n, n).CopyTo(sum);
                else
                {
                    sum.Clear();
                    foreach ((int offset, float weight) in s_filter)
                    {
                        int row = y + offset;
                        row = row < 0 ? 0 : row >= _height ? _height - 2 : row;
                        TensorPrimitives.MultiplyAdd(plane.AsSpan(row * n, n), weight, sum, sum);
                    }
                }
                for (int x = 0; x < n; x++) BinaryPrimitives.WriteHalfLittleEndian(target[(2 * x)..], Truncate((Half)sum[x], ChromaBits));
            }
            finally { ArrayPool<float>.Shared.Return(scratch); }
        }

        /// <summary>half::round(): keeps the given number of bits of the significand.</summary>
        private static Half Truncate(Half value, int bits)
        {
            int h = BitConverter.HalfToUInt16Bits(value), sign = h & 0x8000, e = h & 0x7fff;
            e >>= 9 - bits;
            e += e & 1;
            e <<= 9 - bits;
            if (e >= 0x7c00) e = h >> 10 - bits << 10 - bits;
            return BitConverter.UInt16BitsToHalf((ushort)(sign | e));
        }

        public void Dispose()
        {
            ArrayPool<float>.Shared.Return(_y);
            if (!_hasChroma) return;
            ArrayPool<float>.Shared.Return(_ry);
            ArrayPool<float>.Shared.Return(_by);
        }
    }
}
