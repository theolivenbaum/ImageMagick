# MagickSharp

A port of [ImageMagick](https://imagemagick.org) to C#. It reads, edits and writes images with the options of the `magick`
command, without native libraries and without unsafe code. It needs .NET 11.

Every operator and format is compared with the original, pixel by pixel. MagickSharp is not affiliated with or endorsed by
ImageMagick Studio LLC.

| Package | What it is |
|---|---|
| `MagickSharp` | The library |
| `MagickSharp.Pdf` | Adds reading of PDF, PostScript and EPS |
| `magick-sharp` | The command line, as a .NET tool |

## Library

```csharp
using MagickSharp;
using MagickSharp.Coders;

// The same options, in the same order, as on the command line.
List<Image> images = ImageFile.ReadFile("photo.jpg");
images = CommandLine.Apply(images, ["-resize", "800x600", "-unsharp", "0x1"]);
ImageFile.WriteFile(images, "photo.webp");
foreach (Image image in images) image.Dispose();
```

Pixels are `float` samples from 0 to 65535, interleaved:

```csharp
using Image image = new(256, 64);
for (int y = 0; y < image.Height; y++)
{
    Span<float> row = image.MutableRow(y);
    for (int x = 0; x < image.Width; x++) row.Slice(x * image.Channels, image.Channels).Fill(x * 257f);
}
ImageFile.WriteFile([image], "gradient.png");
```

To read PDF, PostScript and EPS, add `MagickSharp.Pdf` and call this once:

```csharp
MagickSharp.Pdf.PdfSupport.Register();
```

## Command line

```
dotnet tool install -g magick-sharp
magick-sharp photo.jpg -resize 50% -quality 85 small.jpg
magick-sharp identify small.jpg
```

## Formats

PNG, JPEG, GIF, WebP, AVIF, JPEG XL, JPEG 2000, TIFF, BMP, PSD, OpenEXR and many more;
`magick-sharp -list format` prints them all. HEIC is not part of these packages, because its codec, HEVC, is covered by
patents.

## Licence

The [ImageMagick licence](https://imagemagick.org/license/). Code ported from other libraries, such as OpenJPEG and libjxl,
keeps their licences; the texts are in the folder `licenses` of each package.
