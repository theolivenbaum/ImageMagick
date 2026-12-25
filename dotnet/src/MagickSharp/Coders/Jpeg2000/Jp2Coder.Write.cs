using System.Buffers;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text;
using MagickSharp.Coders.Lossy;

namespace MagickSharp.Coders.Jpeg2000;

internal sealed partial class Jp2Coder
{
    /// <summary>Port of WriteJP2Image().</summary>
    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        using Image image = images[0].Clone();
        ImageAttributes a = image.Attributes;
        EncoderSettings s = new()
        {
            Resolutions = settings.Option("jp2:number-resolutions") is { } number ? OptionParser.Integer(number) : ResolutionCount(image.Width, image.Height),
            Comment = a.Properties.TryGetValue("comment", out string? comment) && comment is not null ? Encoding.UTF8.GetBytes(comment) : null,
        };
        if (settings.Quality is { } quality && quality != 0 && quality != 100)
        {
            s.Distortions[0] = quality;
            (s.FixedQuality, s.AllocateRates) = (true, false);
        }
        if (settings.Option("extract") is { } extract)
        {
            Rect tile = default;
            GeometryFlags flags = Geometry.ParseRect(extract, ref tile);
            (s.TileWidth, s.TileHeight, s.Tiled) = (tile.Width, (flags & GeometryFlags.Height) != 0 ? tile.Height : tile.Width, true);
            if ((flags & GeometryFlags.X) != 0) s.TileX = tile.X;
            if ((flags & GeometryFlags.Y) != 0) s.TileY = tile.Y;
            s.Resolutions = ResolutionCount(s.TileWidth, s.TileHeight);
        }
        if (settings.Option("jp2:quality") is { } qualities)
        {
            s.Layers = ParseList(qualities, s.Distortions);
            (s.FixedQuality, s.AllocateRates) = (true, false);
        }
        s.Progression = settings.Option("jp2:progression-order")?.ToUpperInvariant() switch
        {
            "RLCP" => J2kProgression.Rlcp,
            "RPCL" => J2kProgression.Rpcl,
            "PCRL" => J2kProgression.Pcrl,
            "CPRL" => J2kProgression.Cprl,
            _ => J2kProgression.Lrcp,
        };
        if (settings.Option("jp2:rate") is { } rates)
        {
            s.Layers = ParseList(rates, s.Rates);
            s.AllocateRates = true;
        }
        int dx = 1, dy = 1;
        if (settings.SamplingFactor is { } sampling)
        {
            GeometryFlags flags = Geometry.Parse(sampling, out GeometryInfo factors);
            if ((flags & GeometryFlags.Rho) != 0) dx = (int)Math.Max(factors.Rho, 1);
            dy = (flags & GeometryFlags.Sigma) != 0 ? (int)Math.Max(factors.Sigma, 1) : dx;
        }

        bool gray = image.Colorspace is Colorspace.Gray or Colorspace.LinearGray;
        int channels = 3;
        J2kColorSpace space = J2kColorSpace.Srgb;
        if (image.Colorspace == Colorspace.YUV) space = J2kColorSpace.Sycc;
        else
        {
            if (gray) (channels, space) = (1, J2kColorSpace.Gray);
            else if (!Operators.AlphaChannel.IsSrgbCompatible(image.Colorspace)) ColorspaceTransform.Convert(image, Colorspace.sRGB);
            if (image.HasAlpha) channels++;
        }
        s.ComponentTransform = channels == 3;
        int depth = a.Depth == 1 && format is "JPT" or "JP2" ? 2 : a.Depth;
        // The original asks the library for an encoder of the JPIP format, which it does not have.
        if (format == "JPT") throw new MagickException("UnableToEncodeImageFile");
        if (depth is < 1 or > 31 || dx > 255 || dy > 255) throw new MagickException("UnableToEncodeImageFile: unsupported precision or subsampling");
        long x1 = (image.Width - 1L) * dx + 1, y1 = (image.Height - 1L) * dy + 1;
        if (x1 > int.MaxValue || y1 > int.MaxValue) throw new MagickException("UnableToEncodeImageFile: image too large");

        J2kImage target = new() { X1 = (uint)x1, Y1 = (uint)y1, ColorSpace = space, Components = new J2kComponent[channels] };
        for (int c = 0; c < channels; c++)
            target.Components[c] = new J2kComponent { Dx = (uint)dx, Dy = (uint)dy, W = (uint)image.Width, H = (uint)image.Height, Precision = depth };
        if (channels == 4) target.Components[3].Alpha = 1;
        else if (channels == 2 && space == J2kColorSpace.Gray) target.Components[1].Alpha = 1;
        if (a.Depth == 12)
        {
            if (image.Width == 4096 || image.Height == 2160) s.Cinema = 4;
            else if (image.Width == 2048 || image.Height == 1080) s.Cinema = 2;
            // The profile takes back the subsampling, but not in the components that exist by then.
        }

        ISampleSource source = dx == 1 && dy == 1 ? new Samples(image, channels, depth) : new Subsampled(new Samples(image, channels, depth), image, channels, dx, dy);
        try
        {
            using CodestreamBuffer buffer = new();
            J2kWriter.Write(buffer, target, source, s, format != "J2K");
            output.Write(buffer.Written);
        }
        finally
        {
            (source as IDisposable)?.Dispose();
        }
    }

    /// <summary>CalculateNumResolutions().</summary>
    private static int ResolutionCount(int width, int height)
    {
        int i = 1;
        while (i < 6 && width >= 1 << i && height >= 1 << i) i++;
        return i;
    }

    /// <summary>Numbers between commas; returns the count of the original, which includes a missing last one.</summary>
    private static int ParseList(string text, float[] values)
    {
        int i = 0;
        for (int p = 0; i < values.Length - 1; i++)
        {
            int start = p;
            while (start < text.Length && char.IsWhiteSpace(text[start])) start++;
            int end = start;
            double v = Geometry.ReadDouble(text, ref end);
            if (end == start) break;
            values[i] = (float)v;
            int comma = text.IndexOf(',', p);
            if (comma < 0) break;
            p = comma + 1;
        }
        return i + 1;
    }

    /// <summary>Samples of the image, scaled to the precision of the file as the original does: truncated, not rounded.</summary>
    private sealed class Samples(Image image, int channels, int depth) : ISampleSource
    {
        private readonly double _scale = ((1ul << depth) - 1) / 65535.0;

        public void Read(int component, int x, int y, Span<int> row)
        {
            int n = image.Channels;
            // Alpha is the last channel of both; gray images have one colour.
            int channel = component == channels - 1 && channels is 2 or 4 ? n - 1 : component;
            ReadOnlySpan<float> source = image.Row(y)[(x * n + channel)..];
            if (Avx.IsSupported)
            {
                Vector256<double> scale = Vector256.Create(_scale);
                Vector256<int> step = Vector256.Create(0, 3, 6, 1, 4, 7, 2, 5);
                while (row.Length >= 8 && source.Length >= 8 * n)
                {
                    Vector256<float> v = n switch
                    {
                        1 => Vector256.Create(source),
                        3 => ByThree(Vector256.Create(source), Vector256.Create(source[8..]), Vector256.Create(source[16..]), step),
                        _ => Vector256.Create(source[0], source[n], source[2 * n], source[3 * n], source[4 * n], source[5 * n], source[6 * n], source[7 * n]),
                    };
                    Vector256.Create(Avx.ConvertToVector128Int32WithTruncation(Avx.ConvertToVector256Double(v.GetLower()) * scale),
                        Avx.ConvertToVector128Int32WithTruncation(Avx.ConvertToVector256Double(v.GetUpper()) * scale)).CopyTo(row);
                    row = row[8..];
                    source = source[(8 * n)..];
                }
            }
            for (int i = 0; i < row.Length; i++) row[i] = Convert(_scale * source[i * n]);
        }

        /// <summary>Every third element of 24.</summary>
        private static Vector256<float> ByThree(Vector256<float> a, Vector256<float> b, Vector256<float> c, Vector256<int> step)
        {
            // Elements 0 3 6 | 1(9) 4(12) 7(15) | 2(18) 5(21) lie at different places of their vectors.
            Vector256<float> low = Vector256.ConditionalSelect(Vector256.Create(-1, 0, 0, -1, 0, 0, -1, 0).AsSingle(), a, b);
            Vector256<float> all = Vector256.ConditionalSelect(Vector256.Create(0, 0, -1, 0, 0, -1, 0, 0).AsSingle(), c, low);
            return Vector256.Shuffle(all, step);
        }

        /// <summary>A C cast on x86: values out of range give the smallest integer.</summary>
        private static int Convert(double v) => v is > -2147483649.0 and < 2147483648.0 ? (int)v : int.MinValue;
    }

    /// <summary>
    /// With -sampling-factor the original squeezes the samples of the image into the beginning of the components, whose
    /// rest stays zero although they keep the full size.
    /// </summary>
    private sealed class Subsampled : ISampleSource, IDisposable
    {
        private readonly int[][] _planes;
        private readonly int _width;

        public Subsampled(Samples samples, Image image, int channels, int dx, int dy)
        {
            _width = image.Width;
            int size = checked(image.Width * image.Height);
            _planes = new int[channels][];
            var row = new int[_width];
            double rx = 1.0 / dx, ry = 1.0 / dy;
            for (int c = 0; c < channels; c++)
            {
                int[] plane = _planes[c] = ArrayPool<int>.Shared.Rent(size);
                plane.AsSpan(0, size).Clear();
                for (int y = 0; y < image.Height; y++)
                {
                    samples.Read(c, 0, y, row);
                    double start = y * ry * _width * rx;
                    for (int x = 0; x < row.Length; x++) plane[(int)(start + x * rx)] = row[x];
                }
            }
        }

        public void Read(int component, int x, int y, Span<int> row) => _planes[component].AsSpan(y * _width + x, row.Length).CopyTo(row);

        public void Dispose()
        {
            foreach (int[] plane in _planes) ArrayPool<int>.Shared.Return(plane);
        }
    }
}
