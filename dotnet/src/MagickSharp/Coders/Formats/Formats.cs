using MagickSharp.Coders.Formats;

namespace MagickSharp.Coders
{
    internal static partial class BuiltinCoders
    {
        static partial void RegisterFormats(List<IImageCoder> coders)
        {
            coders.Add(new PsdCoder());
        }
    }
}
