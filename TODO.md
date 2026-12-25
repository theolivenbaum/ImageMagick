# MagickSharp: port status

Status: `[x]` done and validated, `[~]` in progress or partial, `[ ]` not started. A box is checked only when its cases pass
against the original and its benchmarks are within 2x.

## Foundation
- [x] Solution, no-unsafe enforcement, CI definitions disabled
- [x] Reference build script and oracle (imref)
- [x] Harness: validation, warmed-up benchmarks, system fingerprint
- [x] Image model with copy-on-write, geometry, colours, options, command-line pipeline, virtual pixels

## Operators (MagickCore)
- [~] transform.c: flip; to do: flop, transpose, transverse, rotate 90, crop, chop, splice, extent, shave, trim, roll
- [ ] resize.c: resize with all filters, scale, sample, thumbnail, magnify, adaptive, resample
- [ ] effect.c: blur, sharpen, unsharp, motion, rotational, selective, bilateral, edge, emboss, despeckle, adaptive
- [ ] morphology.c: kernels, convolve, all methods
- [ ] statistic.c: statistic, evaluate, function, evaluate-sequence, polynomial
- [ ] colorspace.c, gem.c
- [ ] enhance.c: level, gamma, contrast, sigmoidal, CLUT, equalize, normalize, modulate, negate, CLAHE, colour matrix
- [ ] threshold.c: threshold, adaptive, auto, ordered dither, range, colour
- [~] composite.c: all operators, validated; final benchmark pending
- [~] compare.c: all metrics and -compare; PHASH/PHASE tests skipped until blur, morphology and colorspaces are merged; to do: subimage search
- [~] decorate.c, paint.c: validated; to do: tile patterns as floodfill fill
- [ ] channel.c
- [~] layer.c, append, smush: validated; to do: montage, `-layers composite` through `null:`
- [ ] distort.c, resample.c, shear.c, deskew
- [ ] quantize.c, segment.c, histogram.c, k-means, dithering
- [ ] visual-effects.c: noise, charcoal, sepia, vignette, wave, swirl, implode, shadow, ...
- [ ] fx.c
- [~] draw.c, annotate.c: MVG, strokes, gradients, patterns, clip paths and text, text bit-exact; to do: `+antialias` text, colour bitmap
  fonts, default font and lookup by name, family, style and weight, most `%` escapes, 14 cases marked `#~` in draw.txt that need
  other branches
- [ ] profile.c (ICC), property.c (EXIF, format escapes), identify
- [ ] fourier.c, feature.c, vision.c (connected components)

## Coders
- [ ] PNM family, PNG, BMP, GIF, QOI, farbfeld, TGA, PCX, SGI, MIFF, ICO
- [ ] JPEG, TIFF, WebP
- [ ] Pseudo formats: xc, gradient, plasma, pattern
- [ ] Long tail: PSD, HDR, EXR, DPX, SVG, PDF, HEIC/AVIF, JPEG XL, JPEG 2000 ...
