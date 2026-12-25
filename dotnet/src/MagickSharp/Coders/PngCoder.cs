using System.Buffers;

namespace MagickSharp.Coders;

internal static partial class BuiltinCoders
{
    static partial void RegisterPng(List<IImageCoder> coders) => coders.AddRange([new PngCoder(), new JngCoder(), new MngCoder()]);
}

/// <summary>PNG and its fixed-layout variants (coders/png.c).</summary>
internal sealed class PngCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["PNG", "PNG8", "PNG24", "PNG32", "PNG48", "PNG64", "PNG00"];
    public bool CanWrite => true;

    internal static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];

    public bool Matches(ReadOnlySpan<byte> header) => header.StartsWith(Signature);

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        if (!Matches(data.Span)) throw CoderSupport.Corrupt("improper image header");
        return [new PngDecoder(data, settings).Decode()];
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
        => PngEncoder.Write(images[0], output, format, settings);
}
