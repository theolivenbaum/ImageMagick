using System.Buffers;
using MagickSharp.Coders.Exr;

namespace MagickSharp.Coders.Formats;

/// <summary>OpenEXR, high dynamic range images (coders/exr.c).</summary>
internal sealed class ExrCoder : IImageCoder
{
    private const int MaxChannels = 54;

    /// <summary>-compress names by the compression of the file.</summary>
    private static readonly string[] s_compressions = ["None", "RLE", "ZipS", "Zip", "Piz", "Pxr24", "B44", "B44A", "DWAA", "DWAB"];

    public IReadOnlyList<string> Formats { get; } = ["EXR"];
    public bool CanWrite => true;
    public bool CopiesData => true;
    public string Name => "High Dynamic-range (HDR)";
    public bool Matches(ReadOnlySpan<byte> h) => h.StartsWith((ReadOnlySpan<byte>)[0x76, 0x2f, 0x31, 0x01]);

    /// <summary>Where the samples of a channel go: a sample of the pixel, or a meta channel.</summary>
    private readonly record struct Target(int Channel, int Meta);

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        Session session = settings.Session;
        ExrFile file = new(data);
        if (!file.IsValid) throw Fail(file.Messages, "unable to open image `'");
        ExrPart part = file.Part;
        ExrBox box = part.DataWindow!.Value;
        if (box.MinX >= box.MaxX || box.MinY >= box.MaxY) throw Fail(file.Messages, "corrupt image `'");
        if (part.IsDeep) throw Fail(file.Messages, "ImageTypeNotSupported `'");
        List<string> errors = file.Messages;
        if (settings.IsPing)
        {
            Report(errors.Select(Describe));
            return [Finish(CoderSupport.NewImage(box.Width, box.Height, Colorspace.sRGB, false, data.Length, LargestRatio(part.Compression!.Value) * 16, clear: true))];
        }
        if (file.ReadChunkTable() is not { } table) throw Fail(errors, "corrupt image `'");
        bool isTiled = part.IsTiled;
        if (!(isTiled ? file.TryGetTile(table, 0, 0, errors, out _) : file.TryGetBand(table, 0, errors, out _))) throw Fail(errors, "corrupt image `'");
        if (isTiled && (part.LevelsX, part.LevelsY) != (1, 1)) throw Fail(errors, $"Unsupported number of levels `{part.LevelsX} {part.LevelsY}'");
        List<ExrChannel> channels = part.Channels!;
        if (channels.Count >= MaxChannels) throw Fail(errors, "maximum channels exceeded `'");
        (Target[] targets, bool hasAlpha, List<string> meta) = Assign(channels, errors);
        long rowWidth = isTiled ? part.Tiles!.Value.Width : box.Width;
        if (rowWidth > int.MaxValue / channels.Sum(static c => c.Bytes)) throw Fail(errors, "memory allocation failed `'");

        bool isGray = channels.Count == 1 && targets[0] == new Target(0, -1) && NameOf(channels[0].Name, PrefixLength(channels)) is 'Y' or 'y' && !hasAlpha;
        Image image = CoderSupport.NewImage(box.Width, box.Height, isGray ? Colorspace.Gray : Colorspace.sRGB, hasAlpha, data.Length,
            LargestRatio(part.Compression!.Value) * channels.Min(static c => (double)c.XSampling * c.YSampling), clear: true);
        try
        {
            image.SetMetaChannels(meta.Count);
            // Alpha is the last sample of a pixel.
            for (int i = 0; i < targets.Length; i++) if (targets[i].Channel < 0 && targets[i].Meta < 0) targets[i] = new(image.Channels - 1, -1);
            if (!(isTiled ? ReadTiles(file, table, image, targets, errors) : ReadBands(file, table, image, targets, errors))) throw Fail(errors, null);
            Report(errors.Select(Describe));
        }
        catch
        {
            image.Dispose();
            throw;
        }
        for (int i = 0; i < meta.Count; i++) image.Attributes.Properties[$"exr:meta-channel.{i}"] = meta[i];
        return [Finish(image)];

        Image Finish(Image image)
        {
            (image.Attributes.Gamma, image.Attributes.Compression) = (1, s_compressions[(int)part.Compression!.Value]);
            return image;
        }

        // Equal messages in succession count once, as in ThrowException().
        void Report(IEnumerable<string> messages)
        {
            string? last = null;
            if (session.CollectsErrors) foreach (string s in messages) if (s != last) session.Error(last = s);
        }

        // The original reports every message of the library as an error of its own.
        MagickException Fail(List<string> messages, string? last)
        {
            string[] all = [.. messages.Select(Describe), .. last is null ? (string[])[] : [last]];
            Report(all.SkipLast(1));
            return new(all.Length > 0 ? all[^1] : "corrupt image `'");
        }

        static string Describe(string message) => message.StartsWith("Unsupported channel data type", StringComparison.Ordinal) ? message : $"CorruptImage `{message}'";
    }

    /// <summary>The best a compression method can do, in pixels per byte, when all is of one colour.</summary>
    private static double LargestRatio(ExrCompression compression) => compression switch
    {
        ExrCompression.None => 0.5,
        ExrCompression.Rle => 32,
        ExrCompression.ZipS or ExrCompression.Zip or ExrCompression.Pxr24 => Zlib.MaxRatio / 2,
        ExrCompression.Piz => 2048,
        ExrCompression.B44 or ExrCompression.B44A => 6,
        _ => 32 * Zlib.MaxRatio,
    };

    /// <summary>Length of the name of a layer that all channels belong to.</summary>
    private static int PrefixLength(List<ExrChannel> channels)
    {
        int n = channels[0].Name.LastIndexOf('.') + 1;
        return channels.TrueForAll(c => string.CompareOrdinal(c.Name, 0, channels[0].Name, 0, n) == 0) ? n : 0;
    }

    private static char NameOf(string name, int prefix) => prefix < name.Length ? name[prefix] : '\0';

    /// <summary>InitializeEXRChannels(): the first letter of a name decides. An alpha channel gets -1 in both numbers.</summary>
    private static (Target[] Targets, bool HasAlpha, List<string> Meta) Assign(List<ExrChannel> channels, List<string> errors)
    {
        int prefix = PrefixLength(channels);
        Target[] targets = new Target[channels.Count];
        List<string> meta = [];
        bool hasAlpha = false;
        for (int i = 0; i < targets.Length; i++)
        {
            ExrChannel c = channels[i];
            if (c.Type == ExrPixelType.UInt)
            {
                errors.Add($"Unsupported channel data type `{(int)c.Type}'");
                break;
            }
            switch (char.ToUpperInvariant(NameOf(c.Name, prefix)))
            {
                case 'R' or 'Y': targets[i] = new(0, -1); break;
                case 'G': targets[i] = new(1, -1); break;
                case 'B': targets[i] = new(2, -1); break;
                case 'A': targets[i] = new(-1, -1); hasAlpha = true; break;
                default:
                    targets[i] = new(-1, meta.Count);
                    meta.Add(c.Name);
                    break;
            }
        }
        return (targets, hasAlpha, meta);
    }

    // ---- Pixels ------------------------------------------------------------------------------------------------------

    private static bool ReadBands(ExrFile file, long[] table, Image image, Target[] targets, List<string> errors)
    {
        ExrPart part = file.Part;
        if (errors.Count > 0 && errors[^1].StartsWith("Unsupported", StringComparison.Ordinal)) return false;
        if (part.HasLineSampling || part.Channels!.Exists(static c => c.XSampling > 1)) return ReadSubsampled(file, table, image, targets, errors);
        int lines = part.LinesPerChunk, top = part.DataWindow!.Value.MinY;
        FirstFailure failure = new();
        RowParallel.ForRange(part.Chunks, (long)image.Width * lines * part.Channels!.Count * Cost(part), (from, to) =>
        {
            using ChunkReader reader = new(file, image.Width);
            for (int i = from; i < to && !failure.IsBefore(i); i++)
            {
                List<string> messages = [];
                if (!file.TryGetBand(table, i, messages, out ExrChunk chunk) || !reader.Read(chunk, messages)) failure.Report(i, messages);
                else reader.Store(image, 0, i * lines, targets);
            }
        });
        return failure.AddTo(errors);
    }

    private static bool ReadTiles(ExrFile file, long[] table, Image image, Target[] targets, List<string> errors)
    {
        ExrPart part = file.Part;
        if (errors.Count > 0 && errors[^1].StartsWith("Unsupported", StringComparison.Ordinal)) return false;
        (uint width, uint height, _) = part.Tiles!.Value;
        int across = part.TileCountX[0], down = part.TileCountY[0];
        FirstFailure failure = new();
        RowParallel.ForRange(down, (long)image.Width * Math.Min(height, image.Height) * part.Channels!.Count * Cost(part), (from, to) =>
        {
            using ChunkReader reader = new(file, (int)Math.Min(width, image.Width));
            for (int y = from; y < to; y++)
                for (int x = 0, i = y * across; x < across && !failure.IsBefore(i); x++, i++)
                {
                    List<string> messages = [];
                    if (!file.TryGetTile(table, x, y, messages, out ExrChunk chunk) || !reader.Read(chunk, messages)) failure.Report(i, messages);
                    else reader.Store(image, (int)(x * width), (int)(y * height), targets);
                }
        });
        return failure.AddTo(errors);
    }

    private static int Cost(ExrPart part) => part.Compression is ExrCompression.None ? 1 : 8;

    /// <summary>
    /// Channels with fewer samples than pixels. The original does not spread them: they fill the beginning of the lines, and what
    /// lies behind keeps the samples of earlier chunks.
    /// </summary>
    private static bool ReadSubsampled(ExrFile file, long[] table, Image image, Target[] targets, List<string> errors)
    {
        ExrPart part = file.Part;
        int lines = Math.Min(part.LinesPerChunk, image.Height), width = image.Width;
        float[][] kept = [.. targets.Select(_ => new float[width * lines])];
        using ChunkReader reader = new(file, width);
        for (int i = 0; i < part.Chunks; i++)
        {
            if (!file.TryGetBand(table, i, errors, out ExrChunk chunk) || !reader.Read(chunk, errors)) return false;
            reader.Unpack(kept, width);
            for (int row = 0; row < chunk.Height; row++)
            {
                int y = i * part.LinesPerChunk + row;
                for (int c = 0; c < targets.Length; c++)
                {
                    ReadOnlySpan<float> s = kept[c].AsSpan(row * width, width);
                    if (targets[c].Meta >= 0) s.CopyTo(image.MutableMetaRow(targets[c].Meta, y));
                    else Planes.Insert(s, image.MutableRow(y), targets[c].Channel, image.Channels);
                }
            }
        }
        return true;
    }

    /// <summary>Of all chunks that fail in several threads the first one counts, as the original stops there.</summary>
    private sealed class FirstFailure
    {
        private volatile int _index = int.MaxValue;
        private List<string> _messages = [];

        public bool IsBefore(int index) => _index < index;

        public void Report(int index, List<string> messages)
        {
            lock (this)
            {
                if (index >= _index) return;
                (_index, _messages) = (index, messages);
            }
        }

        public bool AddTo(List<string> errors)
        {
            errors.AddRange(_messages);
            return _index == int.MaxValue;
        }
    }

    /// <summary>Decodes chunks; one per thread.</summary>
    private sealed class ChunkReader(ExrFile file, int width) : IDisposable
    {
        private byte[] _data = [];
        private readonly float[] _line = ArrayPool<float>.Shared.Rent(width * 4);
        private ExrPlane[] _planes = [];
        private ExrChunk _chunk;

        public bool Read(in ExrChunk chunk, List<string> messages)
        {
            ExrPart part = file.Part;
            if (_planes.Length == 0 || part.HasLineSampling || chunk.Width != _chunk.Width || chunk.Height != _chunk.Height)
                _planes = ExrPlane.Of(part.Channels!, chunk.Width, chunk.Height, chunk.StartY);
            _chunk = chunk;
            if (_data.Length < chunk.UnpackedSize)
            {
                if (_data.Length > 0) ArrayPool<byte>.Shared.Return(_data);
                _data = ArrayPool<byte>.Shared.Rent(chunk.UnpackedSize);
            }
            ReadOnlySpan<byte> packed = file.Data.Span.Slice((int)chunk.Offset, chunk.PackedSize);
            Span<byte> data = _data.AsSpan(0, chunk.UnpackedSize);
            if (part.Compression == ExrCompression.None)
            {
                data.Clear();
                packed[..Math.Min(packed.Length, data.Length)].CopyTo(data);
                return true;
            }
            // Tiles count their lines from the top of the image, but they have no channels where that matters.
            if (ExrCodecs.Decode(part.Compression!.Value, _planes, chunk.StartY, chunk.Height, packed, data)) return true;
            messages.Add($"Unable to decompress image data {chunk.PackedSize} -> {chunk.UnpackedSize}");
            messages.Add("Decode pipeline unable to decompress data");
            return false;
        }

        /// <summary>Puts the pixels of a chunk without subsampling into the image.</summary>
        public void Store(Image image, int x, int y, ReadOnlySpan<Target> targets)
        {
            ReadOnlySpan<byte> s = _data.AsSpan(0, _chunk.UnpackedSize);
            int n = _chunk.Width, channels = image.Channels;
            // The usual files have their channels in the order B G R, after alpha.
            bool isRgb = targets.Length >= 3 && targets[^3..].SequenceEqual([new Target(2, -1), new Target(1, -1), new Target(0, -1)]);
            for (int row = 0; row < _chunk.Height; row++)
            {
                Span<float> pixels = image.MutableRow(y + row).Slice(x * channels, n * channels);
                for (int c = 0; c < targets.Length; c++)
                {
                    int bytes = _planes[c].RowBytes;
                    bool isColor = isRgb && c >= targets.Length - 3;
                    Span<float> line = _line.AsSpan(isColor ? targets[c].Channel * n : 3 * n, n);
                    if (targets[c].Meta >= 0) line = image.MutableMetaRow(targets[c].Meta, y + row).Slice(x, n);
                    Convert(s[..bytes], line);
                    s = s[bytes..];
                    if (targets[c].Meta < 0 && !isColor) Planes.Insert(line, pixels, targets[c].Channel, channels);
                }
                if (!isRgb) continue;
                if (channels == 3) Planes.Interleave(_line.AsSpan(0, 3 * n), pixels);
                else Planes.InterleaveColors(_line.AsSpan(0, 3 * n), pixels);
            }
        }

        /// <summary>generic_unpack(): lines without samples of a channel are left out.</summary>
        public void Unpack(float[][] kept, int width)
        {
            ReadOnlySpan<byte> s = _data.AsSpan(0, _chunk.UnpackedSize);
            for (int row = 0; row < _chunk.Height; row++)
                for (int c = 0; c < _planes.Length; c++)
                {
                    ExrPlane p = _planes[c];
                    if (!p.HasLine(_chunk.StartY + row)) continue;
                    if (s.Length < p.RowBytes) return;
                    Convert(s[..p.RowBytes], kept[c].AsSpan(row / p.Channel.YSampling * width, p.Width));
                    s = s[p.RowBytes..];
                }
        }

        private static void Convert(ReadOnlySpan<byte> s, Span<float> line)
        {
            if (s.Length == 2 * line.Length) SampleConversion.FromHalf(s, line);
            else SampleConversion.FromSingle(s, line);
        }

        public void Dispose()
        {
            if (_data.Length > 0) ArrayPool<byte>.Shared.Return(_data);
            ArrayPool<float>.Shared.Return(_line);
        }
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
        => ExrWriter.Write(images[0], output, settings);
}
