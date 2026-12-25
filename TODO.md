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
595 benchmarks, 2026-12-25, 4 cores of a Xeon at 2.30 GHz, nothing else running. Time relative to the original:

| | Geometric mean | Slower than the original | Slowest |
|---|---|---|---|
| 4 threads | 0.18x | 12 | 1.69x (random-threshold) |
| 1 thread | 0.27x | 43 | 1.81x (PICT, 256 colours, write) |

- [ ] Largest allocations left: BZip writing (15-30 MB per image), seamless blend with 4 threads (22 MB)
- [ ] Measure again on a quiet machine, with the formats added since: JPEG 2000, EXR, XWD, PDF, PostScript
- [ ] XWD palette writing takes 2-3x the original's time (`IndexedImage.Fill`)
- [ ] Start-up of the command line (about 125 ms, the original 18 ms): try ReadyToRun

## Operators (MagickCore)
- [x] transform.c: validated
- [x] resize.c, liquid-rescale: validated
- [x] effect.c, local-contrast, guided-filter: validated, also on CMYK, Lab and linear input
- [x] morphology.c: validated
- [x] statistic.c: validated
- [~] colorspace.c, colour syntax, illuminants: validated; to do: the rest of gem.c
- [x] enhance.c: validated
- [x] threshold.c: validated
- [x] composite.c: all operators, validated
- [x] compare.c: metrics, -compare and subimage search validated
- [~] decorate.c, paint.c: validated; to do: tile patterns as floodfill fill
- [~] channel.c: alpha, separate, combine, -channel-fx validated; operators with meta channels validated; to do:
  statistics after `-channel A -separate`
- [x] layer.c, append, smush, montage: validated
- [~] distort.c, resample.c, shear.c, deskew: validated. Random virtual pixels match on one thread, except in operators that
  fetch a pixel several times (motion blur, kuwahara ...)
- [~] quantize.c, k-means, dithering, unique colours, -remap FILE, -type, -monochrome, -depth, segment.c: validated; to do:
  rest of histogram.c
- [~] visual-effects.c: validated. Wavelet denoise under 32 pixels differs where the original reads out of bounds
- [x] fx.c, with `%[fx:]` escapes: validated
- [~] draw.c, annotate.c, type.c: drawing, text, font lookup, colour and bitmap glyphs and `+antialias` text
  validated; to do: partial image after a drawing error
- [~] Image masks (read, write, composite; -region, -clip-path): validated for every operator family; to do: -colors followed
  by -colorspace, seamless blend on CMYK with alpha. -canny ends where the original loops for ever
- [~] property.c, EXIF/IPTC/XMP, identify (plain, verbose, JSON, YAML), command line and the programs convert, mogrify,
  composite, compare, montage, identify, conjure, stream, with usage texts and lists: validated through whole command lines;
  to do: options still missing (`-cdl`, `-encipher`, `-decipher`, `-integral`, `-reshape`, `-shuffle` ...)
- [~] profile.c: managed ICC engine (port of Little CMS) validated; to do: floating-point tags, named colours, 2 or 5+
  channels
- [x] fourier.c, vision.c (connected components), feature.c (texture, Hough lines, mean shift): validated

## Coders
- [~] PNM family, PNG, MNG, JNG, BMP, GIF, QOI, farbfeld, TGA, PCX, SGI, MIFF, ICO, raw: read and write validated; to do:
  MIFF LZMA, when PNG writes tIME
- [~] JPEG: baseline, progressive and arithmetic, bit-exact reading, byte-identical writing; to do: 12-bit and lossless JPEG,
  float DCT, `jpeg:dct-method` on read, MPO, JPS
- [~] TIFF: strips, tiles, BigTIFF, 1-32 bit, None/LZW/Deflate/PackBits/JPEG/old-style JPEG/Zstd/LZMA/WebP/CCITT/JBIG, PTIF,
  EXIF directories validated; to do: LERC, LogLuv, old-style JPEG in tiles or planes, Photoshop layers
- [~] WebP: lossy, lossless, alpha and animation validated; to do: keyframe spacing of animations
- [x] Pseudo formats: xc, canvas, gradients, pattern, tile, plasma, label, caption, text, inline, `null:`, `mpr:`, `info:`
  and built-in images validated
- [x] SVG (the original's internal renderer) and MVG: validated; external references are never allowed
- [x] PSD, HDR, DPX, CIN, DDS, SUN, XBM, XPM, WBMP, PICT, VIFF, VICAR, FITS, PCD, PALM, SIXEL, XCF, MAT, IPL, JNX, JBIG, TXT,
  YUV and about 25 smaller formats: validated
- [~] JPEG 2000 (port of OpenJPEG 2.5.0, reads HTJ2K, too): exact, files byte-identical. On purpose unlike the original, which
  damages some tiled lossless files and returns gray for reduced or cropped HTJ2K; to do: benchmarks on a quiet machine
- [~] OpenEXR, XWD: read and write validated; to do: benchmarks on a quiet machine
- [~] PDF, PS, EPS, EPT: writing ported, mostly byte-identical; reading in MagickSharp.Pdf through X-Ray. Page sizes and counts
  are exact, pixels cannot be (the original uses Ghostscript); to do: XPS, direct PDF to PS conversion, PS3 clip path
- [ ] X-Ray.PS: shadings with an array of functions are rejected, CMYK colours become RGB
- [ ] JPEG XL, HEIC, AVIF
- [~] Pixel model: meta channels in all operators, read from TIFF and PSD; to do: writers
