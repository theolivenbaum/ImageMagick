using MagickSharp.Coders.Heif;
using MagickSharp.Coders.Hevc;

namespace MagickSharp.Hevc;

/// <summary>Adds HEVC pictures (HEIC files) to MagickSharp. HEVC is covered by patents; using it may need a licence.</summary>
public static class HevcSupport
{
    /// <summary>Call once before the first HEIC file is read or written. Further calls do nothing.</summary>
    public static void Register() => HeifCodecs.Register(new HevcCodec());
}
