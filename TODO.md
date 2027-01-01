# MagickSharp: port status

Status: `[x]` done and validated, `[~]` in progress or partial, `[ ]` not started. A box is checked only when its cases pass
against the original and its benchmarks are within 2x.

## Foundation
- [x] Solution, no-unsafe enforcement, CI definitions disabled
- [x] Reference build script and oracle (imref)
- [x] Harness: validation, warmed-up benchmarks, system fingerprint
- [x] Pool checks for tests: `MAGICKSHARP_CHECK_POOLS=1` fills rented buffers with NaN and reports misuse
- [x] Image model with copy-on-write, geometry, colours, options, command-line pipeline, virtual pixels

## Performance
780 benchmarks, 2027-01-01, after the fixes of the review, 4 cores of a Xeon at 2.30 GHz, nothing else running. Time relative to the original:

| | Geometric mean | Slower than the original | Slowest |
|---|---|---|---|
| 4 threads | 0.18x | 13 | 1.50x (reading LZMA-compressed MIFF) |
| 1 thread | 0.31x | 65 | 1.58x (writing lossless HEIC) |

On one thread the original is limited to one core, too: its AVIF and HEIC encoders ignore its thread limit.

- [ ] Largest allocations left: PostScript reading (380 MB for a 1080p image), lossless JPEG XL writing (40-50 MB per image)
- [ ] Above the original's time on one core: HEIC writing (1.2-1.6x), LZMA (1.2-1.5x), `-rotate 90` (1.35x), AVIF writing (up to 1.3x),
  lossy WebP and lossless JPEG XL reading, lossless WebP writing, `-compare` with alpha (1.2-1.3x), `-complex` polar (1.3x);
  on four: LZMA reading (1.5x), fax writing (1.3-1.5x), JPEG with `jpeg:size` (1.2-1.4x)
- [x] Palette files: readers keep the indices, too; file to file 0.15-0.55x, MAP writing 0.15-0.54x
- [x] Asynchronous reading and writing, cancellation everywhere: every case was cancelled at up to 25 places. At 1920x1080 work
  stops within 0.17 s
- [x] `ImagePipeline`, typed methods for the options, and `ImageFile.ConvertAsync` from stream to stream. What
  has no method on purpose is in `ImagePipelineTests.WithoutMethod`, with the method to use instead
- [ ] Cancellation within a page of a PDF: X-Ray.Pdf takes no token, so a page is drawn to the end of its band
- [ ] Start-up of the command line (about 125 ms, the original 18 ms): try ReadyToRun

## Review against the C source (2027-01)
Six areas were read against the original and tested with several hundred thousand generated commands and files. The confirmed
findings are fixed, a few of them in part. What is known to differ still:
- [ ] `+antialias` text with different x and y density: right size within 2 px, other glyph pixels (HarfBuzz.Net hints for one
  scale only)
- [ ] `-distort Barrel`: 2 random cases up to 113 of 65535 off, perhaps rounding; random virtual pixels with `-channel` on images
  with alpha; black of CMYK after `-interpolate Background`; `-posterize 3 -brightness-contrast 0x100` (73 of 65535)
- [ ] PHASE metric with a read mask in Lab, from the fourth digit on
- [ ] Order and number of warnings for some damaged JPEG and TIFF files (the images agree)
- [ ] `-channel-fx red=>read-mask`; 16-bit gray PSD is PseudoClass with 65536 entries in the original
- On purpose, because the original returns uninitialised memory or files that nothing can read: `-magnify` with `-channel`,
  `-evaluate-sequence` with `-channel`, big-endian float TIFF with predictor 3, TIFF tiles of several samples below 8 bits,
  planar RGB TIFF written as gray, bilevel PSD with a palette, float MAT, VICAR and 64-bit FITS
- On purpose: `-profile exif:FILE` attaches the profile (the original drops it silently); WebP files of a few bytes that announce
  a canvas of gigabytes are refused

## Operators (MagickCore)
- [x] transform.c: validated
- [x] resize.c, liquid-rescale: validated
- [x] effect.c, local-contrast, guided-filter: validated, also on CMYK, Lab and linear input
- [x] morphology.c: validated
- [x] statistic.c: validated
- [x] colorspace.c, gem.c, colour syntax, illuminants: validated
- [x] enhance.c: validated
- [x] threshold.c: validated
- [x] composite.c: all operators, validated
- [x] compare.c: metrics, -compare and subimage search validated
- [x] decorate.c, paint.c: validated
- [x] channel.c: alpha, separate, combine, -channel-fx validated; operators with meta channels: validated
- [x] layer.c, append, smush, montage: validated
- [~] distort.c, resample.c, shear.c, deskew: validated. Random virtual pixels are fetched in the original's order; to do:
  together with masks or meta channels
- [x] quantize.c, histogram.c, k-means, dithering, unique colours, -remap FILE, -type, -monochrome, -depth, segment.c: validated
- [~] visual-effects.c: validated. Wavelet denoise under 32 pixels differs where the original reads out of bounds
- [x] fx.c, with `%[fx:]` escapes: validated
- [x] draw.c, annotate.c, type.c: drawing, text, font lookup, colour and bitmap glyphs and `+antialias` text: validated
- [x] Image masks (read, write, composite; -region, -clip-path): validated for every operator family. -canny ends where the original loops for ever
- [~] property.c, EXIF/IPTC/XMP, identify (plain, verbose, JSON, YAML), command line and the programs convert, mogrify,
  composite, compare, montage, identify, conjure, stream, with usage texts and lists: validated through whole command lines;
  to do: plus forms with unusable arguments (33 operators, montage), wrong setting values in conjure, `-monitor`,
  `-interlace partition` for YUV in separate files
- [x] profile.c: managed ICC engine (port of Little CMS) validated, with floating-point tags; named colours and 2 or 5+ inks
  are refused as in the original
- [x] fourier.c, vision.c (connected components), feature.c (texture, Hough lines, mean shift): validated

## Coders
- [x] PNM family, PNG, MNG, JNG, BMP, GIF, QOI, farbfeld, TGA, PCX, SGI, MIFF with all compressions, ICO, raw: read and write
  validated
- [x] JPEG: baseline, progressive and arithmetic, all DCT methods, MPO, JPS: bit-exact reading, byte-identical writing. 12-bit
  and lossless files are refused, as by the original's libjpeg-turbo
- [x] TIFF: strips, tiles, BigTIFF, 1-32 bit, all compressions that the original reads, LERC, LogLuv, PixarLog, NeXT and
  ThunderScan included, old-style JPEG in tiles and planes, PTIF, EXIF directories, Photoshop layers: validated
- [x] WebP: lossy, lossless, alpha and animation, with the frames that libwebp chooses: validated
- [x] Pseudo formats: xc, canvas, gradients, pattern, tile, plasma, hald, label, caption, text, inline, `null:`, `mpr:`, `info:`
  and built-in images validated
- [x] SVG (the original's internal renderer) and MVG: validated; external references are never allowed
- [x] PSD, HDR, DPX, CIN, DDS, SUN, XBM, XPM, WBMP, PICT, VIFF, VICAR, FITS, PCD, PALM, SIXEL, XCF, MAT, IPL, JNX, JBIG, TXT,
  YUV and about 25 smaller formats: validated
- [ ] Formats that the original has and we lack:
  - single channels: R, G, B, A, C, M, Y, K, O
  - raw mosaics of cameras: BAYER, BAYERA
  - medicine, science and volumes: DCM, VIPS, PGX
  - fax and icons: FAX, G3, G4, CAL, CALS, ICN, RGF
  - graphics programs, games and hand-held devices: ASE, ASEPRITE, CIP, PCL, PDB, PWP, SCT, SF3, SFW, STI, TM2, UIL, WPG, WBINFO
  - braille: BRF, UBRL, UBRL6, ISOBRL, ISOBRL6
  - parts of an image: CLIP, MASK, MATTE, KERNEL, THUMBNAIL
  - generated or assembled: ASHLAR, CUBE, FRACTAL, STEGANO, STRIMG, VID
  - text: HTML, HTM, SHTML, FTXT
  - fonts as images: TTF, OTF, TTC, PFA, PFB, DFONT
  - the pixel cache: MPC, CACHE
  - with programs or libraries outside: APNG and video (through ffmpeg), camera raw (DNG, CR2, NEF and others), ORA, PANGO, C2PA,
    X, SCREENSHOT, and the addresses HTTP, HTTPS, FTP, FILE
- [x] JPEG 2000 (port of OpenJPEG 2.5.0, reads HTJ2K, too): exact, files byte-identical. On purpose unlike the original, which
  damages some tiled lossless files and returns gray for reduced or cropped HTJ2K
- [x] OpenEXR, XWD: read and write validated
- [~] PDF, PS, EPS, EPT: writing ported, mostly byte-identical; reading in MagickSharp.Pdf through X-Ray. Page sizes and counts
  are exact, pixels cannot be (the original uses Ghostscript); to do: XPS, direct PDF to PS conversion, PS3 clip path
- [~] JPEG XL (port of libjxl 0.7.0): reading exact, writing with the original's choices up to effort 7; to do: the search of
  efforts 8 and 9, half size at quality 5 and below, patches; two files with odd upsampling differ, probably defects of libjxl.
  Kept on purpose: linear gray files stay LinearGray with gamma 1 (the original calls them Gray, which changes the colours).
- [~] HEIC, HEIF (own HEVC codec for still pictures, up to 12 bit, 4:0:0 to 4:4:4): validated; to do: sequences (need a
  reference with libheif 1.18), files from phones, one level of difference in 12-bit lossless writing with matrix 2.
  HEVC is covered by patents: it is the package MagickSharp.Hevc, and off in the command line without `--enable-hevc`.
  Kept on purpose: `heic:speed` is ignored for HEIC, where the original fails (its HEVC encoder has no such parameter).
  Missing: `heic:chroma-downsampling=sharp-yuv`, which does the same as no option.
- [~] AVIF (port of dav1d's still-picture decoder, own encoder with parts of libaom): validated; to do: predicted frames
  (layered files, which the original opens; sequences), in the encoder intra block copy and 4x4 blocks (lossless graphics are
  14-35% larger than the original's), rectangular partitions, CDEF
- [~] Pixel model: meta channels in all operators, TIFF, PSD, MIFF, TXT and FL32; to do: FTXT, MPC, `-channel-fx` with index
  and mask channels, `-fft` of small images with meta channels
