namespace MagickSharp.Coders.JpegXl;

internal sealed partial class JxlFrame
{
    private void DecodeVarDctGlobal(ref JxlBitReader br) => throw new NotImplementedException();
    private void DecodeVarDctDc(ref JxlBitReader br, int group) => throw new NotImplementedException();
    private void DecodeAcMetadata(ref JxlBitReader br, int group) => throw new NotImplementedException();
    private void FinishVarDctDc() => throw new NotImplementedException();
    private void DecodeVarDctAcGlobal(ref JxlBitReader br) => throw new NotImplementedException();
    private void ReleaseVarDct() { }
}

internal sealed class JxlGroupDecoder(JxlFrame frame) : IDisposable
{
    internal void Decode(ref JxlBitReader br, int group, int pass) => throw new NotImplementedException();
    internal void Finish(int group) => frame.ToString();
    public void Dispose() { }
}
