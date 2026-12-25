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

    /// <summary>C's atoi: anything that is no number counts as zero.</summary>
    private static int LeadingNumber(string text)
    {
        ReadOnlySpan<char> s = text.AsSpan().TrimStart();
        int length = !s.IsEmpty && s[0] is ('-' or '+') ? 1 : 0;
        while (length < s.Length && char.IsAsciiDigit(s[length])) length++;
        return int.TryParse(s[..length], out int v) ? v : length > 9 ? int.MaxValue : 0;
    }

    public EncodedPicture Encode(YuvPicture picture, HeifEncodeOptions options) 
    {
        int quality = options.Quality == 0 ? 50 : Math.Clamp(options.Quality, 1, 100), speed = 6;
        if (options.Speed is { } text && (speed = LeadingNumber(text)) is < 0 or > 9) throw new MagickException($"AV1: bad speed '{text}'");
        int q = options.Lossless ? 0 : (int)(((100 - quality) * 63 + 50L) / 100);
        // The quantiser steps of libaom's command line: multiples of four up to 249.
        int baseQ = q switch { 63 => 255, 62 => 249, _ => q * 4 };
        NclxColor? color = options.IsAlpha ? null : options.Color;
        return Av1Encoder.Encode(picture, baseQ, 9 - speed, color, options.IsAlpha || options.Color.FullRange);
    }
}
