using System.Buffers;

namespace MagickSharp.Coders.Lossy;

internal sealed partial class JpegCoder
{
    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
        => throw new MagickException("not yet");
}
