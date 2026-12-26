# MagickSharp

A port of [ImageMagick](https://imagemagick.org) to C#. It reads, edits and writes images with the options of the `magick`
command, without native libraries and without unsafe code. It needs .NET 11.

Every operator and format is compared with the original, pixel by pixel. MagickSharp is not affiliated with or endorsed by
ImageMagick Studio LLC.

| Package | What it is |
|---|---|
| `MagickSharp` | The library |
| `MagickSharp.Pdf` | Adds reading of PDF, PostScript and EPS |
| `MagickSharp.Hevc` | Adds HEIC. HEVC is covered by patents: read its licence first |
| `magick-sharp` | The command line, as a .NET tool |

## Library

```csharp
using MagickSharp;
using MagickSharp.Coders;

List<Image> images = ImageFile.ReadFile("photo.jpg");
images = new ImagePipeline().AutoOrient().Resize(800, 600).Unsharp(0, 1).Apply(images);
ImageFile.WriteFile(images, "photo.webp");
foreach (Image image in images) image.Dispose();
```

From stream to stream, without files in between:

```csharp
await ImageFile.ConvertAsync(input, output, "WEBP", p => p.Resize(800, 600).WithQuality(85), token);
```

### Pipelines

An `ImagePipeline` has methods with typed arguments for the operators of the `magick` command. Methods that start with
`With` are settings for what follows. A pipeline can be kept and used by several threads at once:

```csharp
using MagickSharp.Operators;

using Image logo = ImageFile.ReadFile("logo.png")[0];
ImagePipeline avatar = new ImagePipeline()
    .Resize(256, 256, ResizeMode.Fill)
    .WithGravity(Gravity.Center).Extent(256, 256)
    .WithGravity(Gravity.SouthEast).Composite(logo, ComposeOperator.Over, 8, 8)
    .WithFill(Colors.White).WithPointSize(18).WithGravity(Gravity.South).Annotate("50% off", 0, 10)
    .WithQuality(85);
```

`Group` works on images apart, as parentheses do on the command line. This puts a shadow behind each picture:

```csharp
new ImagePipeline()
    .Group(g => g.CloneImage().WithBackground(Colors.Black).Shadow(60, 4, 6, 6))
    .SwapImages()
    .WithBackground(Colors.Transparent).Layers(LayerMethod.Merge).Repage();
```

`Colors` has the common colours, and `ColorParser.Parse("#336699")` reads all others. `ForEach` calls your own code for every image. `Options` takes options of the command line for settings that have no method, and
`CommandLine.Apply(images, ["-resize", "800x600"])` takes nothing else. Options can name files: do not pass on text from
others in them. The text of `Annotate` and `Property` is always taken as it is.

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
images = await new ImagePipeline().Resize(800, 600).ApplyAsync(images, cancellationToken: token);
await ImageFile.WriteFileAsync(images, "photo.webp", cancellationToken: token);
foreach (Image image in images) image.Dispose();
```

`ImageFile.ReadAsync` and `ImageFile.WriteAsync` do the same with streams. All methods, also those that are not
asynchronous, take a token and throw `OperationCanceledException`. A file is only opened when its contents are complete, so
cancelling never leaves one that is cut off. `Apply` disposes its inputs when it fails or is cancelled.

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
`magick-sharp -list format` prints them all. HEIC needs the package `MagickSharp.Hevc`. Its codec, HEVC, is covered by
patents of third parties, and the package comes without a licence to them: whoever uses it is responsible for obtaining those
that are needed. The command line comes without it.

## Licence

The [ImageMagick licence](https://imagemagick.org/license/). Code ported from other libraries, such as OpenJPEG and libjxl,
keeps their licences; the texts are in the folder `licenses` of the packages. `MagickSharp.Hevc` has a licence of its own.
