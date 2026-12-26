namespace MagickSharp.Coders.Heif;

/// <summary>Chroma formats by their number in HEVC (chroma_format_idc).</summary>
internal enum ChromaFormat { Monochrome, Yuv420, Yuv422, Yuv444 }

/// <summary>Colour description by code points of ITU-T H.273, as in the nclx variant of the colr box.</summary>
internal readonly record struct NclxColor(int Primaries, int Transfer, int Matrix, bool FullRange)
{
    /// <summary>What applies when neither the container nor the bitstream says anything.</summary>
    public static NclxColor Default => new(1, 13, 6, true);
}

/// <summary>What the configuration record of an item says, without decoding the item.</summary>
internal readonly record struct CodecInfo(int LumaDepth, int ChromaDepth, ChromaFormat Chroma);

/// <summary>What the container asks of an encoder.</summary>
internal sealed class HeifEncodeOptions
{
    /// <summary>1..100, or 0 when the user gave none.</summary>
    public int Quality { get; init; }
    /// <summary>The coded samples must come back exactly. Set for a quality of 100.</summary>
    public bool Lossless { get; init; }
    /// <summary>heic:speed, as given.</summary>
    public string? Speed { get; init; }
    /// <summary>The planes are an alpha channel: one luma plane, full range.</summary>
    public bool IsAlpha { get; init; }
    /// <summary>How the samples are to be understood, for the header of the bitstream.</summary>
    public NclxColor Color { get; init; } = NclxColor.Default;
}

/// <param name="Config">Content of the configuration box (hvcC, av1C).</param>
/// <param name="Data">Content of the item.</param>
/// <param name="CodedWidth">
/// Size of the picture that decoders get. When it is larger than the image, the container adds a clean aperture at the
/// top left.
/// </param>
internal readonly record struct EncodedPicture(byte[] Config, byte[] Data, int CodedWidth, int CodedHeight);

/// <summary>
/// A still picture codec for items in a HEIF container. Implementations are stateless and thread-safe (tiles of a grid are
/// decoded in parallel), rent their memory from ArrayPool, and throw MagickException for anything wrong in the data.
/// Registered in <see cref="HeifCodecs"/>.
/// </summary>
internal interface IHeifCodec
{
    /// <summary>Item types of this codec, such as "hvc1"; the first one is written.</summary>
    ReadOnlySpan<string> ItemTypes { get; }
    /// <summary>Type of the configuration box, such as "hvcC".</summary>
    string ConfigType { get; }
    /// <summary>"heic" or "avif": the brand of files with images of this codec.</summary>
    string Brand { get; }
    /// <summary>Alpha channel as this codec's auxC box names it.</summary>
    string AlphaUrn { get; }
    bool CanEncode { get; }

    /// <summary>Reads the configuration record only.</summary>
    CodecInfo Inspect(ReadOnlySpan<byte> config);

    /// <summary>
    /// Decodes one picture, cropped as the bitstream says (conformance window). Must check the size in the bitstream
    /// against <see cref="HeifCodecs.CheckSize"/> before it allocates planes.
    /// </summary>
    YuvPicture Decode(ReadOnlyMemory<byte> config, ReadOnlyMemory<byte> data);

    /// <summary>Encodes a picture; the caller keeps ownership of it.</summary>
    EncodedPicture Encode(YuvPicture picture, HeifEncodeOptions options);
}

/// <summary>The codecs for the images in a container: AV1 is built in, HEVC comes with the package MagickSharp.Hevc.</summary>
internal static class HeifCodecs
{
    private static readonly Lock Gate = new();
    private static volatile IHeifCodec[] _all = [new Av1.Av1Codec()];

    /// <summary>Adds a codec, unless there already is one for its brand.</summary>
    public static void Register(IHeifCodec codec)
    {
        lock (Gate)
            if (ForBrand(codec.Brand) is null) _all = [.. _all, codec];
    }

    public static IHeifCodec? ForItem(string type) => Array.Find(_all, c => c.ItemTypes.Contains(type));
    public static IHeifCodec? ForBrand(string brand) => Array.Find(_all, c => c.Brand == brand);

    /// <summary>True for images in HEVC, whether its codec is there or not.</summary>
    public static bool IsHevc(string type) => type is "hvc1" or "hev1";

    public static MagickException MissingHevc()
        => new("HEIC needs the HEVC codec, which is not enabled: add the package MagickSharp.Hevc and call HevcSupport.Register(), or start magick-sharp with --enable-hevc");

    /// <summary>
    /// Rejects pictures that are far larger than their data could describe, so that a few bytes cannot demand gigabytes.
    /// </summary>
    public static void CheckSize(long width, long height, long dataLength)
    {
        if (width <= 0 || height <= 0) throw new MagickException($"negative or zero image size {width}x{height}");
        if (width > 1 << 20 || height > 1 << 20 || width * height > 1L << 29) throw new MagickException($"width or height exceeds limit {width}x{height}");
        // Arithmetic coding gets below a byte per 64x64 block for flat areas.
        if (width * height > 1L << 24 && width * height / 65536 > dataLength) throw CoderSupport.Truncated();
    }
}
