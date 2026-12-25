using MagickSharp.Icc;
namespace MagickSharp.Coders.JpegXl;
internal sealed class JxlVarDctEncoder(JxlEncoderSettings s, JxlFrameSize f, JxlModularEncoder m, JxlFrameHeader h) : IDisposable
{
    internal void Analyze(Image image, IccProfile? profile) => throw new NotSupportedException($"{s}{f}{m}{h}");
    internal void WriteGlobal(JxlBitWriter w) { }
    internal void WriteLowGroup(JxlBitWriter w, int i) { }
    internal void WriteMetadata(JxlBitWriter w, int i) { }
    internal void WriteCoefficientsGlobal(JxlBitWriter w) { }
    internal void WriteGroup(JxlBitWriter w, int i) { }
    public void Dispose() { }
}
