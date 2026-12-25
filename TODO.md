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
- [ ] composite.c: all operators
- [ ] compare.c: metrics and compare
- [ ] decorate.c, paint.c, channel.c
- [ ] layer.c: flatten, merge, coalesce, optimise; append, montage
- [ ] distort.c, resample.c, shear.c, deskew
- [ ] quantize.c, segment.c, histogram.c, k-means, dithering
- [ ] visual-effects.c: noise, charcoal, sepia, vignette, wave, swirl, implode, shadow, ...
- [ ] fx.c
- [ ] draw.c, annotate.c: MVG paths, gradients, text (FreeType replacement; shaping through the curiosity-ai/harfbuzz C# port)
- [ ] profile.c (ICC), property.c (EXIF, format escapes), identify
- [ ] fourier.c, feature.c, vision.c (connected components)

## Coders
- [ ] PNM family, PNG, BMP, GIF, QOI, farbfeld, TGA, PCX, SGI, MIFF, ICO
- [ ] JPEG, TIFF, WebP
- [ ] Pseudo formats: xc, gradient, plasma, pattern
- [ ] Long tail: PSD, HDR, EXR, DPX, SVG, PDF, HEIC/AVIF, JPEG XL, JPEG 2000 ...
