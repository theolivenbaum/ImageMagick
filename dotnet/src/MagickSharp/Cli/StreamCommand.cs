using System.Buffers.Binary;
using MagickSharp.Coders;
using MagickSharp.Operators;

namespace MagickSharp;

/// <summary>
/// The "stream" program (MagickWand/stream.c, MagickCore/stream.c): writes the samples of images as plain numbers, in the order in
/// which the original's decoders deliver the rows.
/// </summary>
internal static class StreamCommand
{
    private enum Storage { Char, Double, Float, Long, LongLong, Quantum, Short }

    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        "authenticate", "cache", "channel", "colorspace", "compress", "concurrent", "debug", "define", "density", "depth", "duration",
        "extract", "help", "identify", "interlace", "interpolate", "limit", "list", "log", "map", "monitor", "quantize", "quiet",
        "regard-warnings", "respect-parentheses", "sampling-factor", "seed", "set", "size", "storage-type", "synchronize", "taint",
        "transparent-color", "verbose", "version", "virtual-pixel",
    };

    /// <summary>Formats whose files hold the last row first.</summary>
    private static readonly HashSet<string> BottomUp = new(StringComparer.OrdinalIgnoreCase)
    {
        "BMP", "BMP2", "BMP3", "DIB", "ICO", "ICON", "CUR", "ICODIB", "PFM", "PHM", "FITS", "FTS",
    };

    public static int Run(CommandLine line, ReadOnlySpan<string> arguments)
    {
        MagickSettings settings = line.Context.Settings;
        // Unlike the other programs, this one still wants a file name after a list.
        if (arguments.Length == 2 && arguments[0].Equals("-list", StringComparison.OrdinalIgnoreCase)) throw new MagickException("missing required argument `-list'");
        string target = arguments[^1], map = "RGB";
        Storage storage = Storage.Char;
        using Stream output = target == "-" ? settings.StandardOutput : Open(target);
        ToolLine tool = null!;
        tool = new(line)
        {
            Known = Known,
            Target = target,
            Counts = new(StringComparer.OrdinalIgnoreCase) { ["identify"] = 0 },
            Option = (option, value) =>
            {
                switch (option)
                {
                    case "-map": map = value!; return false;
                    case "-storage-type": storage = Enum.Parse<Storage>(value!.Replace("-", "").Replace("_", ""), ignoreCase: true); return false;
                    case "+define" when settings.Option(value!) is null: throw new MagickException($"no such option `{value}'");
                }
                return option[1..].ToLowerInvariant() is not ("map" or "storage-type" or "identify" or "debug");
            },
            File = file =>
            {
                // After an error images are still written, but do not count.
                try
                {
                    List<Image> images = Read(file, settings, map, storage, output);
                    if (!tool.Failed) tool.Images.AddRange(images);
                }
                catch (Exception e) when (e is MagickException and not FatalException or IOException or UnauthorizedAccessException) { tool.Fail(e.Message); }
            },
        };
        try { tool.Process(arguments[..^1]); }
        catch (MagickException e) when (e.Message == "missing required argument `-map'") { throw new MagickException("missing required argument `-san'"); }
        if (tool.Images.Count == 0) throw new MagickException($"missing an image filename `{arguments[^2]}'");
        bool failed = tool.Failed;
        line.Report(stop: false, last: true);
        return failed ? 1 : 0;
    }

    private static FileStream Open(string file)
    {
        try { return File.Create(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new MagickException(ImageFile.CannotOpen(file, e)); }
    }

    private static List<Image> Read(string file, MagickSettings settings, string map, Storage storage, Stream output)
    {
        MagickSettings reader = settings.Clone();
        PathParts parts = new(file);
        string? extract = settings.Option("extract");
        if (parts.Modifier.Length > 0 && !PathParts.IsSceneList(parts.Modifier))
        {
            extract = parts.Modifier;
            file = file[..^(extract.Length + 2)];
        }
        // Files of bare samples are cut while they are read, and what is left is cut again.
        if (extract is not null && FormatInfo.Find((parts.Magick.Length > 0 ? parts.Magick : parts.Extension).ToUpperInvariant()) is { IsRaw: true }) reader.Options["extract"] = extract;
        else reader.Options.Remove("extract");
        Rect area = default;
        if (extract is not null) Geometry.ParseRect(extract, ref area);
        List<Image> images = ImageFile.ReadFile(file, reader);
        double minimum = Number("quantum:minimum") ?? 0.0, maximum = Number("quantum:maximum") ?? 1.0;
        double scale = Number("quantum:scale") ?? (minimum == 0.0 && maximum == 0.0 ? 0.0 : minimum == maximum ? Quantum.Range / minimum : Quantum.Range / (maximum - minimum));
        if (minimum == maximum) minimum = 0.0;
        foreach (Image image in images)
        {
            SampleWriter writer = new(image, map, storage, scale, minimum);
            writer.Write(output, area, BottomUp.Contains(image.Attributes.FormatName) || image.Attributes.FormatName is "TGA" or "ICB" or "VDA" or "VST" && !StartsAtTop(new PathParts(file).Canonical));
        }
        return images;

        double? Number(string name) => settings.Option(name) is { } text ? OptionParser.Number(text) : null;
    }

    /// <summary>The bit of a TGA header that tells the order of the rows.</summary>
    private static bool StartsAtTop(string file)
    {
        if (file == "-") return true;
        using FileStream stream = File.OpenRead(file);
        Span<byte> header = stackalloc byte[18];
        return stream.ReadAtLeast(header, 18, throwOnEndOfStream: false) < 18 || (header[17] & 0x20) != 0;
    }

    /// <summary>Turns the rows of one image into numbers.</summary>
    private readonly struct SampleWriter
    {
        /// <summary>Instead of a channel: a constant, or something computed.</summary>
        private const int Zero = -1, Opaque = -2, Intensity = -3, Opacity = -4;

        private readonly Image _image;
        private readonly int[] _sources;
        private readonly Storage _storage;
        private readonly double _scale, _minimum;

        public SampleWriter(Image image, string map, Storage storage, double scale, double minimum)
        {
            (_image, _storage, _scale, _minimum) = (image, storage, scale, minimum);
            if (map.Length == 0) throw new MagickException($"unable to read image data `{image.Attributes.FileName}'");
            _sources = new int[map.Length];
            bool cmyk = image.Colorspace == Colorspace.CMYK;
            for (int i = 0; i < map.Length; i++)
                _sources[i] = char.ToUpperInvariant(map[i]) switch
                {
                    'R' => 0,
                    'G' => image.ColorChannels > 1 ? 1 : 0,
                    'B' => image.ColorChannels > 1 ? 2 : 0,
                    'A' => image.HasAlpha ? image.AlphaIndex : Opaque,
                    'O' => image.HasAlpha ? Opacity : Zero,
                    'I' => Intensity,
                    'P' => Zero,
                    'C' or 'M' or 'Y' or 'K' when !cmyk => throw new MagickException($"color separated image required `{map}'"),
                    'C' => 0,
                    'M' => 1,
                    'Y' => 2,
                    'K' => 3,
                    _ => throw new MagickException($"unrecognized pixel map `{map}'"),
                };
        }

        private int Size => _storage switch { Storage.Char => 1, Storage.Short => 2, Storage.Double or Storage.LongLong => 8, _ => 4 };

        /// <param name="output">Takes the numbers, in the byte order of the machine.</param>
        /// <param name="area">The part to write, or empty for all.</param>
        /// <param name="flipped">Whether the last row comes first.</param>
        public void Write(Stream output, Rect area, bool flipped)
        {
            (int x, int width, int top, int bottom) = (0, _image.Width, 0, _image.Height);
            if (area.Width > 0 && area.Height > 0)
            {
                x = Math.Max(area.X, 0);
                width = (int)Math.Min(area.Width + (long)Math.Min(area.X, 0), (long)_image.Width - x);
                (top, bottom) = (Math.Max(area.Y, 0), (int)Math.Clamp((long)area.Y + area.Height, 0, _image.Height));
            }
            if (width <= 0) return;
            float[] samples = ArrayPool<float>.Shared.Rent(width * _sources.Length);
            double[] intensity = ArrayPool<double>.Shared.Rent(_image.Width);
            byte[] bytes = ArrayPool<byte>.Shared.Rent(width * _sources.Length * Size);
            try
            {
                Span<float> row = samples.AsSpan(0, width * _sources.Length);
                Span<byte> data = bytes.AsSpan(0, row.Length * Size);
                for (int y = top; y < bottom; y++)
                {
                    int from = flipped ? _image.Height - 1 - y : y;
                    if (_storage is Storage.Double or Storage.Float) Scaled(from, x, width, data, intensity);
                    else
                    {
                        Gather(from, x, row, intensity);
                        Convert(row, data);
                    }
                    output.Write(data);
                }
            }
            finally
            {
                ArrayPool<float>.Shared.Return(samples);
                ArrayPool<double>.Shared.Return(intensity);
                ArrayPool<byte>.Shared.Return(bytes);
            }
        }

        private void Gather(int y, int x, Span<float> target, double[] intensity)
        {
            int channels = _image.Channels, step = _sources.Length;
            ReadOnlySpan<float> source = _image.Row(y)[(x * channels)..];
            for (int c = 0; c < step; c++)
            {
                int index = _sources[c];
                if (index == Intensity)
                {
                    FilterIntensity.Row(_image, y, intensity);
                    for (int i = c, k = x; i < target.Length; i += step) target[i] = (float)intensity[k++];
                }
                else if (index == Opacity)
                    for (int i = c, k = _image.AlphaIndex; i < target.Length; i += step, k += channels) target[i] = Quantum.Range - source[k];
                else if (index < 0)
                    for (int i = c; i < target.Length; i += step) target[i] = index == Opaque ? Quantum.Range : 0f;
                else
                    for (int i = c, k = index; i < target.Length; i += step, k += channels) target[i] = source[k];
            }
        }

        /// <summary>Numbers of the range that the settings give, computed as doubles.</summary>
        private void Scaled(int y, int x, int width, Span<byte> data, double[] intensity)
        {
            const double QuantumScale = 1.0 / Quantum.Range;
            int channels = _image.Channels, step = _sources.Length, size = Size;
            ReadOnlySpan<float> source = _image.Row(y)[(x * channels)..];
            for (int c = 0; c < step; c++)
            {
                int index = _sources[c];
                if (index == Intensity) FilterIntensity.Row(_image, y, intensity);
                for (int i = 0; i < width; i++)
                {
                    double v = index switch
                    {
                        >= 0 => source[i * channels + index],
                        Intensity => intensity[x + i],
                        Opacity => Quantum.Range - source[i * channels + _image.AlphaIndex],
                        Opaque => Quantum.Range,
                        _ => double.NaN,
                    };
                    v = index == Zero ? 0.0 : QuantumScale * v * _scale + _minimum;
                    Span<byte> at = data[((i * step + c) * size)..];
                    if (size == 8) BinaryPrimitives.WriteDoubleLittleEndian(at, v);
                    else BinaryPrimitives.WriteSingleLittleEndian(at, (float)v);
                }
            }
        }

        private void Convert(ReadOnlySpan<float> row, Span<byte> data)
        {
            switch (_storage)
            {
                case Storage.Char: for (int i = 0; i < row.Length; i++) data[i] = Quantum.ToByte(row[i]); break;
                case Storage.Short: for (int i = 0; i < row.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(data[(2 * i)..], Quantum.ToUInt16(row[i])); break;
                case Storage.Quantum: for (int i = 0; i < row.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(data[(4 * i)..], row[i]); break;
                case Storage.Long:
                    for (int i = 0; i < row.Length; i++)
                        BinaryPrimitives.WriteUInt32LittleEndian(data[(4 * i)..], !(row[i] > 0f) ? 0 : 65537.0 * row[i] >= uint.MaxValue ? uint.MaxValue : (uint)(65537.0 * row[i] + 0.5));
                    break;
                default:
                    for (int i = 0; i < row.Length; i++)
                        BinaryPrimitives.WriteUInt64LittleEndian(data[(8 * i)..],
                            !(row[i] > 0f) ? 0 : 281479271743489.0 * row[i] >= 18446744073709551615.0 ? ulong.MaxValue : (ulong)(281479271743489.0 * row[i] + 0.5));
                    break;
            }
        }
    }
}
