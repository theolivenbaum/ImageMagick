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

### Asynchronous use and cancellation

The asynchronous methods read and write files and streams without holding a thread, and work on the pixels on the thread
pool:

```csharp
using CancellationTokenSource source = new(TimeSpan.FromSeconds(10));
CancellationToken token = source.Token;

List<Image> images = await ImageFile.ReadFileAsync("photo.jpg", cancellationToken: token);
images = await CommandLine.ApplyAsync(images, ["-resize", "800x600"], cancellationToken: token);
await ImageFile.WriteFileAsync(images, "photo.webp", cancellationToken: token);
foreach (Image image in images) image.Dispose();
```

`ImageFile.ReadAsync` and `ImageFile.WriteAsync` do the same with streams. All methods, also those that are not
asynchronous, take a token and throw `OperationCanceledException`. A file is only opened when its contents are complete, so
cancelling never leaves one that is cut off. `CommandLine.Apply` disposes its inputs when it fails or is cancelled.

For operators that are called directly, and to check the token in your own loops:

```csharp
using MagickSharp.Operators;

using (Cancellation.Enter(token)) Effect.Blur(image, 0, 8);
```

Calls may run at the same time if each has its own images and settings.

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
