using MagickSharp.Coders.Heif;

namespace MagickSharp.Coders.Av1;

/// <summary>AV1 still pictures in a HEIF container: the codec of AVIF.</summary>
internal sealed class Av1Codec : IHeifCodec
{
    private static readonly string[] s_itemTypes = ["av01"];

    public ReadOnlySpan<string> ItemTypes => s_itemTypes;
    public string ConfigType => "av1C";
    public string Brand => "avif";
    public string AlphaUrn => "urn:mpeg:mpegB:cicp:systems:auxiliary:alpha";
    public bool CanEncode => true;

    public CodecInfo Inspect(ReadOnlySpan<byte> config)
    {
        if (config.Length < 4 || config[0] != 0x81) throw new MagickException("AV1: bad configuration record");
        int b = config[2], depth = (b & 0x40) == 0 ? 8 : (b & 0x20) == 0 ? 10 : 12;
        ChromaFormat chroma = (b & 0x10) != 0 ? ChromaFormat.Monochrome : (b & 8) == 0 ? ChromaFormat.Yuv444
            : (b & 4) == 0 ? ChromaFormat.Yuv422 : ChromaFormat.Yuv420;
        return new(depth, depth, chroma);
    }

    public YuvPicture Decode(ReadOnlyMemory<byte> config, ReadOnlyMemory<byte> data)
    {
        long length = data.Length;
        Av1Picture p = Av1Decoder.Decode(config.Length > 4 ? config[4..] : default, data, (w, h) => HeifCodecs.CheckSize(w, h, length),
            out Av1SequenceHeader s);
        return ToYuv(p, s);
    }

    private static YuvPicture ToYuv(Av1Picture p, Av1SequenceHeader s)
    {
        ChromaFormat chroma = p.Monochrome ? ChromaFormat.Monochrome : p.SubsamplingX == 0 ? ChromaFormat.Yuv444
            : p.SubsamplingY == 0 ? ChromaFormat.Yuv422 : ChromaFormat.Yuv420;
        // The buffers change owners: p is not disposed.
        YuvPicture y = YuvPicture.Adopt(p.Width, p.Height, chroma, p.BitDepth, p.BitDepth, p.Planes[0], p.Strides[0], p.Origins[0],
            p.Monochrome ? null : p.Planes[1], p.Monochrome ? null : p.Planes[2], p.Monochrome ? 0 : p.Strides[1], p.Monochrome ? 0 : p.Origins[1]);
        y.Color = new NclxColor(s.Primaries, s.Transfer, s.Matrix, s.FullRange);
        return y;
    }

    public EncodedPicture Encode(YuvPicture picture, HeifEncodeOptions options) => throw new MagickException("AV1: writing is not supported yet");
}
