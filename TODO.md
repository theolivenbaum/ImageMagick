# MagickSharp: port status

Status: `[x]` done and validated, `[~]` in progress or partial, `[ ]` not started. A box is checked only when its cases pass
against the original and its benchmarks are within 2x.

## Foundation
- [x] Solution, no-unsafe enforcement, CI definitions disabled
- [x] Reference build script and oracle (imref)
- [x] Harness: validation, warmed-up benchmarks, system fingerprint
- [x] Image model with copy-on-write, geometry, colours, options, command-line pipeline, virtual pixels

## Operators (MagickCore)
- [~] transform.c: validated; final benchmark pending
- [~] resize.c, liquid-rescale: validated; final benchmark pending
- [~] effect.c, local-contrast, guided-filter: validated, also on CMYK, Lab and linear input; final benchmark pending
- [~] morphology.c: validated; final benchmark pending
- [~] statistic.c: validated; final benchmark pending; to do: noise operators in -evaluate-sequence
- [~] colorspace.c: all colorspaces, validated; final benchmark pending; to do: `hsl()`, `lab()` and similar colour syntax,
  `color:illuminant` for -color-threshold colours, the rest of gem.c
- [~] enhance.c: validated; final benchmark pending
- [~] threshold.c: validated; final benchmark pending
- [~] composite.c: all operators, validated; final benchmark pending
- [~] compare.c: metrics, -compare and subimage search validated; to do: PHASH on gray areas (up to 1% off), early stop of
  -similarity-threshold
- [~] decorate.c, paint.c: validated; to do: tile patterns as floodfill fill
- [~] channel.c: alpha, separate, combine, -channel-fx validated; to do: meta channels
- [~] layer.c, append, smush, montage: validated; to do: montage cases in the harness, borders wider than half a labelled tile
- [~] distort.c, resample.c, shear.c, deskew: validated; final benchmark pending; to do: random and dither virtual pixels
- [ ] Remove duplicates: Operators/Fft.cs and Core/PlaneTransform.cs; Core/ImageStatistics.cs and Color/PixelStatistics.cs
- [~] quantize.c, k-means, dithering, unique colours, -remap FILE, -type, -monochrome, -depth, segment.c: validated; to do: rest
  of histogram.c
- [~] visual-effects.c: validated; final benchmark pending; to do: wavelet denoise differs below 32 pixels
- [~] fx.c: validated; to do: colour functions other than rgb, gray and cmyk; `%[fx:]` escapes
- [~] draw.c, annotate.c: MVG, strokes, gradients, patterns, clip paths and text, text bit-exact; to do: `+antialias` text, colour bitmap
  fonts, default font and lookup by name, family, style and weight
- [~] property.c, identify, command line: escapes, -set, -write, -identify, reading modifiers, multi-file output validated through
  whole command lines (570 `cli` cases); to do: `%[fx:]`, `-identify -verbose`, EXIF/IPTC/XMP, `registry:`, warnings of -set
- [~] profile.c: managed ICC engine (port of Little CMS) validated; to do: floating-point tags, named colours, 2 or 5+ channels
- [~] fourier.c, vision.c (connected components), feature.c (texture, Hough lines, mean shift): validated; final benchmark pending

## Coders
- [~] PNM family, PNG, BMP, GIF, QOI, farbfeld, TGA, PCX, SGI, MIFF, ICO, raw: read and write validated, with palettes of
  any image; to do: PNG8 with Floyd-Steinberg as the original does it, MNG/JNG, MIFF BZip/LZMA, `icon:auto-resize`
- [~] JPEG: baseline and progressive, bit-exact reading, byte-identical writing; final benchmark pending; to do: arithmetic coding,
  12-bit and lossless JPEG, `jpeg:size`, `jpeg:q-table`, EXIF re-sync
- [~] TIFF: strips, tiles, BigTIFF, 1-32 bit, None/LZW/Deflate/PackBits/JPEG/Zstd/CCITT validated; final benchmark pending; to do:
  old-style JPEG, LZMA, LogLuv, JBIG, WebP in TIFF, EXIF directories, layers, chromaticity, -type Palette, PTIF test
- [~] WebP: lossy, lossless, alpha and animation validated; final benchmark pending; to do: keyframe spacing of animations
- [~] Pseudo formats: xc, canvas, gradients, pattern, tile, plasma, `null:`, `mpr:`, `info:` validated; to do: built-in images
- [ ] Long tail: PSD, HDR, EXR, DPX, SVG, PDF, HEIC/AVIF, JPEG XL, JPEG 2000 ...
