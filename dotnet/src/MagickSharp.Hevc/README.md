# MagickSharp.Hevc

Adds reading and writing of HEIC pictures to [MagickSharp](https://www.nuget.org/packages/MagickSharp), with an HEVC (H.265)
codec for still pictures in C#. It has no native libraries and no unsafe code, and needs .NET 11.

> [!WARNING]
> **HEVC is covered by patents of third parties, and this package comes without a licence to them.** If you ship or run
> software that uses it, you are responsible for finding out whether you need patent licences, and for obtaining them. The
> licence of this package also has you indemnify Curiosity GmbH against patent claims that arise from your software. Read
> [LICENSE](https://github.com/theolivenbaum/ImageMagick/blob/main/dotnet/src/MagickSharp.Hevc/LICENSE) before you use it.
>
> If you only need small files, consider AVIF: it is in MagickSharp itself and does not need this package.

## Use

Call `Register` once, before the first HEIC file:

```csharp
using MagickSharp;
using MagickSharp.Coders;
using MagickSharp.Hevc;

HevcSupport.Register();

List<Image> images = ImageFile.ReadFile("photo.heic");
ImageFile.WriteFile(images, "photo.jpg");
foreach (Image image in images) image.Dispose();
```

Always use the same version of `MagickSharp` and `MagickSharp.Hevc`.

It handles still pictures of up to 12 bits per sample, in gray and with colours in 4:2:0, 4:2:2 and 4:4:4. Image sequences and
video are not supported.

## Licence

BSD 2-Clause with a clause on third-party patents; see `LICENSE` in the package. `MagickSharp` has the ImageMagick licence.
MagickSharp is not affiliated with or endorsed by ImageMagick Studio LLC.
