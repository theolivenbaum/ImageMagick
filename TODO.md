# MagickSharp: port status

Status: `[x]` done and validated, `[~]` in progress or partial, `[ ]` not started. A box is checked only when its cases pass
against the original and its benchmarks are within 2x.

## Foundation
- [x] Solution, no-unsafe enforcement, CI definitions disabled
- [x] Reference build script and oracle (imref)
- [x] Harness: validation, warmed-up benchmarks, system fingerprint
- [x] Image model with copy-on-write, geometry, colours, options, command-line pipeline, virtual pixels

## Operators (MagickCore)
- [~] transform.c: validated; final benchmark pending; to do: `-extent` with other compose operators, crop grids whose overlap
  exceeds the image
- [~] resize.c: validated; final benchmark pending; to do: liquid-rescale
- [~] effect.c: blurs, sharpening, edge, emboss, despeckle, adaptive, kuwahara, canny, shade, spread validated; final benchmark
  pending; to do: local-contrast, guided-filter, other interpolations for -spread, tests on CMYK
- [~] morphology.c: kernels, convolve, all methods validated; final benchmark pending; to do: other `morphology:compose` operators
- [~] statistic.c: evaluate, function, evaluate-sequence, polynomial, statistic validated; to do: random evaluate operators
- [~] colorspace.c: all colorspaces, validated; final benchmark pending; to do: `hsl()`, `lab()` and similar colour syntax,
  `color:illuminant` for -color-threshold colours, the rest of gem.c
- [~] enhance.c: validated; final benchmark pending
- [~] threshold.c: validated; to do: -random-threshold
- [~] composite.c: all operators, validated; final benchmark pending
- [~] compare.c: all metrics and -compare validated; to do: subimage search, PHASH on gray areas (up to 1% off)
- [~] decorate.c, paint.c: validated; to do: tile patterns as floodfill fill
- [~] channel.c: alpha, separate, combine validated; to do: meta channels
- [~] layer.c, append, smush: validated; to do: montage
- [~] distort.c, resample.c, shear.c, deskew: validated; final benchmark pending; to do: `-shear` with other compose operators,
  random and dither virtual pixels
- [ ] Merge the separate interpolation code of Core/Interpolation.cs, Color/PixelInterpolation.cs, Composition/PixelSampler.cs
  and Operators/FilterSampler.cs
- [~] quantize.c, k-means, dithering, unique colours: -remap FILE, -type, -monochrome, -depth: validated; to do: segment.c,
  rest of histogram.c
- [~] visual-effects.c: noise, charcoal, sepia, wave, swirl, implode, shadow, tint, wavelet denoise ... validated; to do: vignette,
  sketch, polaroid, stegano, stereo, morph, plasma, other interpolations; wavelet denoise differs below 32 pixels
- [ ] fx.c
- [~] draw.c, annotate.c: MVG, strokes, gradients, patterns, clip paths and text, text bit-exact; to do: `+antialias` text, colour bitmap
  fonts, default font and lookup by name, family, style and weight
- [~] property.c, identify, command line: escapes, -set, -write, -identify, reading modifiers, multi-file output validated through
  whole command lines (570 `cli` cases); to do: `%[fx:]`, `-identify -verbose`, EXIF/IPTC/XMP, `registry:`, warnings of -set
- [ ] profile.c (ICC)
- [ ] fourier.c, feature.c, vision.c (connected components)

## Coders
- [~] PNM family, PNG, BMP, GIF, QOI, farbfeld, TGA, PCX, SGI, MIFF, ICO, raw: read and write validated, with palettes of
  any image; to do: PNG8 with Floyd-Steinberg as the original does it, MNG/JNG, MIFF BZip/LZMA, `icon:auto-resize`
- [~] JPEG: baseline and progressive, bit-exact reading, byte-identical writing; final benchmark pending; to do: arithmetic coding,
  12-bit and lossless JPEG, `jpeg:size`, `jpeg:q-table`, EXIF re-sync
- [~] TIFF: strips, tiles, BigTIFF, 1-32 bit, None/LZW/Deflate/PackBits/JPEG/Zstd/CCITT validated; final benchmark pending; to do:
  old-style JPEG, LZMA, LogLuv, JBIG, WebP in TIFF, EXIF directories, layers, chromaticity, -type Palette, PTIF test
- [~] WebP: lossy, lossless, alpha and animation validated; final benchmark pending; to do: keyframe spacing of animations
- [~] Pseudo formats: xc, canvas, gradients, pattern, tile validated; `null:`, `mpr:`, `info:` validated; to do: plasma, built-in images (rose:, ...)
- [ ] Long tail: PSD, HDR, EXR, DPX, SVG, PDF, HEIC/AVIF, JPEG XL, JPEG 2000 ...
