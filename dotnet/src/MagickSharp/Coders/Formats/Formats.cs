using MagickSharp.Coders.Formats;

namespace MagickSharp.Coders
{
    internal static partial class BuiltinCoders
    {
        static partial void RegisterFormats(List<IImageCoder> coders)
        {
            coders.Add(new PsdCoder());
            coders.Add(new HdrCoder());
            coders.Add(new DpxCoder());
            coders.Add(new CineonCoder());
            coders.Add(new DdsCoder());
            coders.Add(new ExrCoder());
            coders.Add(new SunCoder());
            coders.Add(new XbmCoder());
            coders.Add(new XpmCoder());
            coders.Add(new DuneCoder());
            coders.Add(new MtvCoder());
            coders.Add(new HrzCoder());
            coders.Add(new WbmpCoder());
            coders.Add(new OtbCoder());
            coders.Add(new MonoCoder());
            coders.Add(new ArtCoder());
            coders.Add(new MapCoder());
            coders.Add(new UyvyCoder());
            coders.Add(new YuvCoder());
            coders.Add(new ViffCoder());
            coders.Add(new VicarCoder());
            coders.Add(new FitsCoder());
            coders.Add(new Fl32Coder());
            coders.Add(new MacPaintCoder());
            coders.Add(new PixCoder());
            coders.Add(new TimCoder());
            coders.Add(new ScrCoder());
            coders.Add(new RlaCoder());
            coders.Add(new RleCoder());
            coders.Add(new CutCoder());
            coders.Add(new InlineCoder());
            coders.Add(new PalmCoder());
            coders.Add(new SixelCoder());
            coders.Add(new IplCoder());
            coders.Add(new JnxCoder());
            coders.Add(new TxtCoder());
            coders.Add(new PcdCoder());
            coders.Add(new XcfCoder());
            coders.Add(new MatCoder());
            coders.Add(new PictCoder());
            coders.Add(new JbigCoder());
            coders.Add(new PesCoder());
            coders.Add(new XwdCoder());
            coders.Add(new MslCoder());
        }
    }
}
