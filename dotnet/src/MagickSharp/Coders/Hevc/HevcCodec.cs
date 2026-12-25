using MagickSharp.Coders.Heif;

namespace MagickSharp.Coders.Hevc;

/// <summary>HEVC (ITU-T H.265) still pictures.</summary>
internal sealed class HevcCodec : IHeifCodec
{
    private static readonly string[] Types = ["hvc1", "hev1"];

    public ReadOnlySpan<string> ItemTypes => Types;
    public string ConfigType => "hvcC";
    public string Brand => "heic";
    public string AlphaUrn => "urn:mpeg:hevc:2015:auxid:1";
    public bool CanEncode => true;

    public CodecInfo Inspect(ReadOnlySpan<byte> config)
    {
        if (config.Length < 23) throw CoderSupport.Truncated();
        return new((config[17] & 7) + 8, (config[18] & 7) + 8, (ChromaFormat)(config[16] & 3));
    }

    public YuvPicture Decode(ReadOnlyMemory<byte> config, ReadOnlyMemory<byte> data) => HevcDecoder.Decode(config.Span, data.Span);

    public EncodedPicture Encode(YuvPicture picture, HeifEncodeOptions options) => HevcEncoder.Encode(picture, options);
}
